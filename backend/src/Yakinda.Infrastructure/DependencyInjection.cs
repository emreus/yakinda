using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Yakinda.Application.Abstractions.Auth;
using Yakinda.Application.Abstractions.Caching;
using Yakinda.Application.Abstractions.Persistence;
using Yakinda.Infrastructure.Auth;
using Yakinda.Infrastructure.Caching;
using Yakinda.Infrastructure.Notifications;
using Yakinda.Infrastructure.Persistence;
using Yakinda.Infrastructure.Persistence.Repositories;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Backplane.StackExchangeRedis;
using ZiggyCreatures.Caching.Fusion.Serialization.SystemTextJson;

namespace Yakinda.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Infrastructure katmanını DI'a kaydeder: Dapper'ın alt çizgili kolon adlarını özelliklere eşlemesini
    /// açar; veritabanı, kimlik doğrulama, cache, bildirim, e-posta ve görsel deposu servislerini ekler;
    /// sistem saatini TimeProvider olarak kaydeder (testlerde sahte saat verilebilsin diye).
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        // snake_case kolonlar <-> PascalCase property'ler (starts_at -> StartsAt)
        DefaultTypeMap.MatchNamesWithUnderscores = true;

        AddPersistence(services, configuration);
        AddAuth(services, configuration);
        AddCaching(services, configuration);
        AddNotifications(services, configuration);
        AddEmail(services, configuration);
        AddMedia(services, configuration);
        AddPayments(services, configuration);

        services.AddSingleton(TimeProvider.System);

        return services;
    }

    /// <summary>
    /// FusionCache: L1 bellek + L2 Redis + Redis backplane.
    /// ConnectionStrings:Redis boşsa sadece bellek içi cache ile çalışır (Redis'siz geliştirme için).
    /// </summary>
    private static void AddCaching(IServiceCollection services, IConfiguration configuration)
    {
        var redis = configuration.GetConnectionString("Redis");

        var fusion = services.AddFusionCache()
            .WithDefaultEntryOptions(FusionCacheService.EntryOptions(TimeSpan.FromMinutes(5)))
            .WithSerializer(new FusionCacheSystemTextJsonSerializer());

        if (!string.IsNullOrWhiteSpace(redis))
        {
            fusion
                .WithDistributedCache(new RedisCache(new RedisCacheOptions
                {
                    Configuration = redis,
                    InstanceName = "yakinda:"
                }))
                .WithBackplane(new RedisBackplane(new RedisBackplaneOptions
                {
                    Configuration = redis
                }));
        }

        services.AddSingleton<ICacheService, FusionCacheService>();
    }

    /// <summary>
    /// Bildirimler: repository'ler (command tarafı), zamanlanmış bildirim üreticisi ve
    /// Expo Push gönderici. İkisi de arka plan servisi (BackgroundService) olarak API ile birlikte çalışır.
    /// </summary>
    private static void AddNotifications(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IDeviceTokenRepository, DeviceTokenRepository>();

        services.AddOptions<PushOptions>().Bind(configuration.GetSection(PushOptions.SectionName));

        services.AddHttpClient(ExpoPushClient.HttpClientName, client =>
            {
                client.BaseAddress = new Uri("https://exp.host/");
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All
            });

        services.AddSingleton<ExpoPushClient>();
        services.AddHostedService<PushDispatcher>();

        // Testler zamanı kendileri yönettiği için kapatabilir (Notifications:SchedulerEnabled = false).
        if (configuration.GetValue("Notifications:SchedulerEnabled", true))
            services.AddHostedService<ScheduledNotificationService>();
    }

    /// <summary>
    /// Mağaza satın alma doğrulaması (öne çıkarma): App Store Server API ve Google Play Developer API istemcileri.
    /// Anahtarlar Store__Apple ve Store__GooglePlay ortam değişkenlerinden okunur.
    /// </summary>
    private static void AddPayments(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Payments.StoreOptions>().Bind(configuration.GetSection(Payments.StoreOptions.SectionName));
        services.AddHttpClient(Payments.AppleStoreClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient(Payments.GooglePlayClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<Payments.AppleStoreClient>();
        services.AddSingleton<Payments.GooglePlayClient>();
        services.AddSingleton<Application.Abstractions.Payments.IStoreVerifier, Payments.StoreVerifier>();
    }

    /// <summary>Email:Smtp:Host ayarlıysa SMTP ile gönderir, değilse e-postaları loga yazar.</summary>
    private static void AddEmail(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Email.EmailOptions>().Bind(configuration.GetSection(Email.EmailOptions.SectionName));

        if (string.IsNullOrWhiteSpace(configuration["Email:Smtp:Host"]))
            services.AddSingleton<Application.Abstractions.Email.IEmailSender, Email.LoggingEmailSender>();
        else
            services.AddSingleton<Application.Abstractions.Email.IEmailSender, Email.SmtpEmailSender>();
    }

    /// <summary>Görseller sunucu diskinde (Media:RootPath) tutulur; API /media altında sunar.</summary>
    private static void AddMedia(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Media.MediaOptions>().Bind(configuration.GetSection(Media.MediaOptions.SectionName));
        services.AddSingleton<Application.Abstractions.Media.IMediaStorage, Media.LocalMediaStorage>();
    }

    /// <summary>
    /// Veritabanı servislerini kaydeder: bağlantı cümlesinden uygulama boyunca tek bir NpgsqlDataSource
    /// (bağlantı havuzu) kurar; okuma tarafının bağlantı fabrikasını, migration çalıştırıcıyı, istek başına
    /// DbSession'ı (aynı nesne IUnitOfWork olarak da verilir) ve repository'leri ekler. Bağlantı cümlesi
    /// yoksa uygulama açılışta hata verir.
    /// </summary>
    private static void AddPersistence(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default tanımlı değil.");

        // NpgsqlDataSource bağlantı havuzunu yönetir; uygulama boyunca tek instance.
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(connectionString).Build());
        services.AddSingleton<IDbConnectionFactory, NpgsqlConnectionFactory>();
        services.AddSingleton<MigrationRunner>();

        // Command tarafı: istek başına tek oturum (bağlantı + transaction)
        services.AddScoped<DbSession>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<DbSession>());

        services.AddScoped<IEventRepository, EventRepository>();
        services.AddScoped<IBlockRepository, BlockRepository>();
        services.AddScoped<IChatRepository, ChatRepository>();
        services.AddScoped<IReportRepository, ReportRepository>();
        services.AddScoped<Moderation.MessageModeration>();
        services.AddScoped<Application.Safety.IReportTargetLookup>(sp => sp.GetRequiredService<Moderation.MessageModeration>());
        services.AddScoped<Application.Safety.IModerationContentRemover>(sp => sp.GetRequiredService<Moderation.MessageModeration>());
        services.AddScoped<IParticipantRepository, ParticipantRepository>();
        services.AddScoped<IPromotionRepository, PromotionRepository>();
        services.AddScoped<IRatingRepository, RatingRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IMediaRepository, MediaRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IPasswordResetRepository, PasswordResetRepository>();
    }

    /// <summary>
    /// Kimlik doğrulamayı kurar. JWT ayarlarını bağlar ve açılışta doğrular (imza anahtarı en az 32
    /// karakter). Şifre özetleyiciyi, token servisini ve UserAccessGuard'ı kaydeder. JWT Bearer'ı yapılandırır:
    /// issuer, audience, imza ve süre denetlenir, saat farkı toleransı 30 saniyedir; token doğrulandıktan
    /// sonra UserAccessGuard ile kullanıcının hâlâ geçerli olduğuna bakılır, değilse istek reddedilir.
    /// </summary>
    private static void AddAuth(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .Validate(o => o.SigningKey.Length >= 32, "Jwt:SigningKey en az 32 karakter olmalı.")
            .Validate(o => o.AccessTokenMinutes > 0 && o.RefreshTokenDays > 0, "Jwt süreleri pozitif olmalı.")
            .ValidateOnStart();

        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddSingleton<UserAccessGuard>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

        // JwtBearer ayarları JwtOptions'tan (DI üzerinden) okunur.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((bearer, jwtOptions) =>
            {
                var jwt = jwtOptions.Value;

                // "sub", "name" gibi claim adları Microsoft'un uzun URI'lerine çevrilmesin.
                bearer.MapInboundClaims = false;
                bearer.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = ClaimNames.Name
                };

                // İmza ve süre geçerli olsa da: kullanıcı yasaklandıysa, silindiyse ya da şifresi sıfırlandıysa token reddedilir.
                bearer.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var guard = context.HttpContext.RequestServices.GetRequiredService<UserAccessGuard>();
                        if (!await guard.IsStillValidAsync(context.Principal, context.HttpContext.RequestAborted))
                            context.Fail("Oturum artık geçerli değil.");
                    }
                };
            });

        services.AddAuthorization();
    }
}
