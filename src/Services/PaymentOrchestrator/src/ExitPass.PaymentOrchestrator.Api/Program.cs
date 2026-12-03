using System.Diagnostics;
using System.Reflection;
using ExitPass.PaymentOrchestrator.Api.Endpoints;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.Observability;
using ExitPass.PaymentOrchestrator.Application.UseCases.InitiateProviderPayment;
using ExitPass.PaymentOrchestrator.Application.UseCases.QueryProviderSessionStatus;
using ExitPass.PaymentOrchestrator.Application.UseCases.RecoverProviderPaymentOutcome;
using ExitPass.PaymentOrchestrator.Application.UseCases.VerifyProviderWebhook;
using ExitPass.PaymentOrchestrator.Application.UseCases.WebPayPaymentIntents;
using ExitPass.PaymentOrchestrator.Contracts.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Integrations;
using ExitPass.PaymentOrchestrator.Infrastructure.Persistence;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.PayMongo;
using ExitPass.PaymentOrchestrator.Infrastructure.Routing;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

const string ServiceName = "ExitPass.PaymentOrchestrator.Api";

ConfigureConfiguration(builder);
ConfigureLogging(builder);
ConfigureServices(builder);

var app = builder.Build();

ConfigureMiddleware(app);
ConfigureEndpoints(app);

app.Run();

static void ConfigureConfiguration(WebApplicationBuilder builder)
{
    ArgumentNullException.ThrowIfNull(builder);

    builder.Configuration.AddEnvironmentVariables();
}

static void ConfigureLogging(WebApplicationBuilder builder)
{
    ArgumentNullException.ThrowIfNull(builder);

    var otlpEndpoint = builder.Configuration["Observability:Otlp:Endpoint"];
    var serviceVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0.0";

    builder.Logging.ClearProviders();

    builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
    builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);

    builder.Logging.AddSimpleConsole(options =>
    {
        options.IncludeScopes = true;
        options.SingleLine = false;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    });

    builder.Logging.Configure(options =>
    {
        options.ActivityTrackingOptions =
            ActivityTrackingOptions.TraceId |
            ActivityTrackingOptions.SpanId |
            ActivityTrackingOptions.ParentId |
            ActivityTrackingOptions.Tags |
            ActivityTrackingOptions.Baggage;
    });

    builder.Logging.AddOpenTelemetry(options =>
    {
        options.IncludeFormattedMessage = true;
        options.IncludeScopes = true;
        options.ParseStateValues = true;

        options.SetResourceBuilder(
            ResourceBuilder.CreateDefault().AddService(
                serviceName: ServiceName,
                serviceVersion: serviceVersion));

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            options.AddOtlpExporter(otlp =>
            {
                otlp.Endpoint = new Uri(otlpEndpoint);
            });
        }
    });
}

static void ConfigureServices(WebApplicationBuilder builder)
{
    ArgumentNullException.ThrowIfNull(builder);

    var services = builder.Services;
    var configuration = builder.Configuration;
    var otlpEndpoint = configuration["Observability:Otlp:Endpoint"];
    var serviceVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0.0";

    services.AddProblemDetails();
    services.AddEndpointsApiExplorer();
    services.AddSwaggerGen(static options =>
    {
        options.SwaggerDoc(
            "v1",
            new OpenApiInfo
            {
                Title = "ExitPass Payment Orchestrator API",
                Version = "v1",
                Description = "Payment provider orchestration, webhook verification, and verified outcome reporting for ExitPass.",
            });

        var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
        var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);

        if (File.Exists(xmlPath))
        {
            options.IncludeXmlComments(xmlPath, includeControllerXmlComments: true);
        }
    });

    services.AddHealthChecks()
        .AddCheck("self", static () => HealthCheckResult.Healthy());

    services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService(
            serviceName: ServiceName,
            serviceVersion: serviceVersion))
        .WithTracing(tracing =>
        {
            tracing
                .AddSource("ExitPass.PaymentOrchestrator.Api")
                .AddSource("ExitPass.PaymentOrchestrator.Application")
                .AddAspNetCoreInstrumentation(options =>
                {
                    options.RecordException = true;
                    options.EnrichWithHttpRequest = (activity, request) =>
                    {
                        if (request.Headers.TryGetValue("X-Correlation-Id", out var correlationId))
                        {
                            activity.SetTag("correlation_id", correlationId.ToString());
                        }

                        activity.SetTag("http.request.method", request.Method);
                        activity.SetTag("url.path", request.Path.Value);
                    };

                    options.EnrichWithHttpResponse = (activity, response) =>
                    {
                        activity.SetTag("http.response.status_code", response.StatusCode);
                    };
                })
                .AddHttpClientInstrumentation(options =>
                {
                    options.RecordException = true;
                });

            if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            {
                tracing.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri(otlpEndpoint);
                });
            }
        })
        .WithMetrics(metrics =>
        {
            metrics
                .AddMeter(PaymentOrchestratorMetrics.MeterName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation();

            if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            {
                metrics.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri(otlpEndpoint);
                });
            }
        });

    RegisterApplicationServices(services);
    RegisterInfrastructureServices(services, configuration);
    ConfigureWebPayReturnUrls(services, configuration);
    ValidateCriticalConfiguration(configuration);
}

static void ConfigureWebPayReturnUrls(IServiceCollection services, IConfiguration configuration)
{
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configuration);

    services.Configure<WebPayReturnUrlOptions>(options =>
    {
        options.PublicBaseUrl =
            configuration["WEBPAY_PUBLIC_BASE_URL"] ??
            configuration["WebPay:PublicBaseUrl"] ??
            string.Empty;
        options.PaymentSuccessPath =
            configuration["WEBPAY_PAYMENT_SUCCESS_PATH"] ??
            configuration["WebPay:PaymentSuccessPath"] ??
            "/webpay/payment-return";
        options.PaymentCancelPath =
            configuration["WEBPAY_PAYMENT_CANCEL_PATH"] ??
            configuration["WebPay:PaymentCancelPath"] ??
            "/webpay/payment-cancelled";
    });

    services.AddOptions<WebPayProviderBindingOptions>()
        .Bind(configuration.GetSection(WebPayProviderBindingOptions.SectionName))
        .PostConfigure(options =>
        {
            var configuredMerchantId = configuration[$"{AubQrphOptions.SectionName}:MerchantId"];
            if (!string.IsNullOrWhiteSpace(configuredMerchantId))
            {
                options.AubMerchantId = configuredMerchantId;
            }
        })
        .Validate(
            options =>
                !string.IsNullOrWhiteSpace(options.AubMerchantProfileCode) &&
                !string.IsNullOrWhiteSpace(options.AubEnvironment) &&
                (!configuration.GetValue<bool>($"{AubQrphOptions.SectionName}:Enabled") ||
                 (!string.IsNullOrWhiteSpace(options.AubMerchantId) &&
                  string.Equals(
                      options.AubMerchantId,
                      configuration[$"{AubQrphOptions.SectionName}:MerchantId"],
                      StringComparison.Ordinal))) &&
                !string.IsNullOrWhiteSpace(options.PayMongoMerchantProfileCode) &&
                !string.IsNullOrWhiteSpace(options.PayMongoEnvironment),
            "WebPay provider binding labels and the enabled AUB merchant identity are required for durable provider-order evidence.")
        .ValidateOnStart();
}

static void RegisterApplicationServices(IServiceCollection services)
{
    ArgumentNullException.ThrowIfNull(services);

    services.AddScoped<InitiateProviderPaymentHandler>();
    services.AddScoped<QueryProviderSessionStatusHandler>();
    services.AddScoped<RecoverProviderPaymentOutcomeHandler>();
    services.AddScoped<WebPayPaymentIntentHandler>();
    services.AddScoped<IProviderPaymentHandoffInitiator, ProviderPaymentHandoffInitiator>();
    services.AddSingleton<IProviderProductResolver, ProviderProductResolver>();
    services.AddScoped<VerifyProviderWebhookHandler>();
    services.AddSingleton<PaymentOrchestratorMetrics>();
}

static void RegisterInfrastructureServices(IServiceCollection services, IConfiguration configuration)
{
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configuration);

    services.AddHttpClient<ICentralPmsPaymentOutcomeReporter, CentralPmsPaymentOutcomeReporter>(static client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
    }).ConfigurePrimaryHttpMessageHandler(static serviceProvider =>
        new CentralPmsStatutoryServicePrincipalHttpMessageHandler(
            serviceProvider.GetRequiredService<IOptions<CentralPmsStatutoryServicePrincipalOptions>>().Value));

    services.AddSingleton<
        IValidateOptions<CentralPmsStatutoryServicePrincipalOptions>,
        CentralPmsStatutoryServicePrincipalOptionsValidator>();
    services.AddOptions<CentralPmsStatutoryServicePrincipalOptions>()
        .Bind(configuration.GetSection(CentralPmsStatutoryServicePrincipalOptions.SectionName))
        .ValidateOnStart();

    services.AddHttpClient<ICentralPmsWebPayClient, CentralPmsWebPayClient>(static client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
    }).ConfigurePrimaryHttpMessageHandler(static serviceProvider =>
        new CentralPmsStatutoryServicePrincipalHttpMessageHandler(
            serviceProvider.GetRequiredService<IOptions<CentralPmsStatutoryServicePrincipalOptions>>().Value));
    services.AddHttpClient<ICentralPmsWebPayStatutoryEvidenceClient, CentralPmsWebPayClient>(static client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
    }).ConfigurePrimaryHttpMessageHandler(static serviceProvider =>
        new CentralPmsStatutoryServicePrincipalHttpMessageHandler(
            serviceProvider.GetRequiredService<IOptions<CentralPmsStatutoryServicePrincipalOptions>>().Value));

    services.AddHttpClient<PayMongoClient>()
        .ConfigurePrimaryHttpMessageHandler(static () => new ProviderApiHttpMessageHandler());
    services.AddHttpClient<AubQrphClient>((serviceProvider, client) =>
    {
        var options = serviceProvider.GetRequiredService<IOptions<AubQrphOptions>>().Value;
        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    }).ConfigurePrimaryHttpMessageHandler(static () => new ProviderApiHttpMessageHandler());
    services.AddScoped<IProviderSessionRepository, ProviderSessionRepository>();
    services.AddScoped<IProviderWebhookEventRepository, ProviderWebhookEventRepository>();
    services.AddScoped<IPaymentProviderRoutingPolicyResolver, PaymentProviderRoutingPolicyResolver>();
    services.AddSingleton<IProviderPreDispatchAvailabilityResolver, PaymentProviderPreDispatchAvailabilityResolver>();

    services.AddScoped<PayMongoCheckoutAdapter>();
    services.AddScoped<IPaymentProviderAdapter, PayMongoCheckoutAdapter>();
    services.AddScoped<IProviderStatusQueryAdapter, PayMongoCheckoutAdapter>();
    services.AddSingleton(new PaymentProviderAdapterRegistration(
        ProviderCode: "PAYMONGO",
        ProviderProduct: "PAYMONGO_CHECKOUT_SESSION",
        CreateAdapter: static serviceProvider => serviceProvider.GetRequiredService<PayMongoCheckoutAdapter>()));

    services.AddSingleton<AubQrphXmlCodec>();
    services.AddSingleton<AubQrphRsaSignatureService>();
    services.AddScoped<AubQrphPaymentAdapter>();
    services.AddScoped<IProviderStatusQueryAdapter>(static serviceProvider =>
        serviceProvider.GetRequiredService<AubQrphPaymentAdapter>());
    services.AddScoped<IAubQrphVerifiedNotificationHandler, AubQrphVerifiedNotificationHandler>();
    services.AddScoped<AubQrphNotificationProcessor>();
    services.AddSingleton(new PaymentProviderAdapterRegistration(
        ProviderCode: "AUB",
        ProviderProduct: ProviderProductCode.AubQrPh,
        CreateAdapter: static serviceProvider => serviceProvider.GetRequiredService<AubQrphPaymentAdapter>()));
    services.AddScoped<IPaymentProviderRegistry, PaymentProviderRegistry>();

    services.AddOptions<PayMongoOptions>()
        .Bind(configuration.GetSection("Payments:Providers:PayMongo"))
        .Validate(
            static options => options.Validate().Count == 0,
            "Payments:Providers:PayMongo contains invalid production settings.")
        .ValidateOnStart();

    services.AddOptions<AubQrphOptions>()
        .Bind(configuration.GetSection(AubQrphOptions.SectionName))
        .Validate(
            static options => !options.Enabled || options.Validate().Count == 0,
            "Payments:Providers:AubQrph contains invalid TEST settings.")
        .Validate(
            static options =>
            {
                if (!options.Enabled)
                {
                    return true;
                }

                try
                {
                    new AubQrphRsaSignatureService(Options.Create(options)).ValidateKeyMaterial();
                    return true;
                }
                catch (AubQrphProtocolException)
                {
                    return false;
                }
            },
            "Payments:Providers:AubQrph key files are unreadable, invalid, or not RSA-2048 material.")
        .ValidateOnStart();
}

static void ValidateCriticalConfiguration(IConfiguration configuration)
{
    ArgumentNullException.ThrowIfNull(configuration);

    var centralPmsBaseUrl = configuration["Integrations:CentralPms:BaseUrl"];
    if (string.IsNullOrWhiteSpace(centralPmsBaseUrl))
    {
        throw new InvalidOperationException(
            "Missing required configuration value 'Integrations:CentralPms:BaseUrl'.");
    }

    var payMongoSecretKey = configuration["Payments:Providers:PayMongo:SecretKey"];
    var payMongoPublicKey = configuration["Payments:Providers:PayMongo:PublicKey"];
    var payMongoBaseUrl = configuration["Payments:Providers:PayMongo:BaseUrl"];

    var payMongoEnabled = configuration.GetValue("Payments:Providers:PayMongo:Enabled", true);
    if (payMongoEnabled && string.IsNullOrWhiteSpace(payMongoSecretKey))
    {
        throw new InvalidOperationException(
            "Missing required configuration value 'Payments:Providers:PayMongo:SecretKey'. Supply it through environment variables or another external configuration provider.");
    }

    if (payMongoEnabled && string.IsNullOrWhiteSpace(payMongoPublicKey))
    {
        throw new InvalidOperationException(
            "Missing required configuration value 'Payments:Providers:PayMongo:PublicKey'. Supply it through environment variables or another external configuration provider.");
    }

    if (payMongoEnabled && string.IsNullOrWhiteSpace(payMongoBaseUrl))
    {
        throw new InvalidOperationException(
            "Missing required configuration value 'Payments:Providers:PayMongo:BaseUrl'. Supply it through environment variables or another external configuration provider.");
    }
}

static void ConfigureMiddleware(WebApplication app)
{
    ArgumentNullException.ThrowIfNull(app);

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }
    else
    {
        app.UseHttpsRedirection();
    }

    app.Use(CorrelationMiddleware);
    app.UseExceptionHandler();
}

static void ConfigureEndpoints(WebApplication app)
{
    ArgumentNullException.ThrowIfNull(app);

    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = static _ => false,
    });

    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = static _ => true,
    });

    app.MapProviderWebhookEndpoints();
    app.MapAubQrphNotificationEndpoints();
    app.MapInternalPaymentEndpoints();
    app.MapWebPayPaymentIntentEndpoints();
    app.MapWebPayStatutoryEvidenceEndpoints();

    app.MapGet("/", static () => Results.Ok("ExitPass Payment Orchestrator API"));
}

static async Task CorrelationMiddleware(HttpContext context, Func<Task> next)
{
    var path = context.Request.Path.Value;

    var isInfrastructureNoisePath =
        string.Equals(path, "/metrics", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/health/live", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/health/ready", StringComparison.OrdinalIgnoreCase);

    if (isInfrastructureNoisePath)
    {
        await next();
        return;
    }

    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();

    var correlationId =
        context.Request.Headers.TryGetValue("X-Correlation-Id", out var headerValue) &&
        !string.IsNullOrWhiteSpace(headerValue)
            ? headerValue.ToString()
            : Guid.NewGuid().ToString();

    context.Response.Headers["X-Correlation-Id"] = correlationId;

    if (Activity.Current is not null)
    {
        Activity.Current.SetTag("correlation_id", correlationId);
        Activity.Current.AddBaggage("correlation_id", correlationId);
    }

    using var scope = logger.BeginScope(new Dictionary<string, object?>
    {
        ["correlation_id"] = correlationId,
        ["service_name"] = ServiceName,
        ["request_method"] = context.Request.Method,
        ["request_path"] = context.Request.Path.Value,
        ["request_host"] = context.Request.Host.Value,
        ["trace_id"] = Activity.Current?.TraceId.ToString(),
        ["span_id"] = Activity.Current?.SpanId.ToString()
    });

    try
    {
        logger.LogInformation("Payment Orchestrator request started.");

        await next();

        if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            logger.LogError(
                "Payment Orchestrator request completed with server error status code {StatusCode}.",
                context.Response.StatusCode);
        }
        else if (context.Response.StatusCode >= StatusCodes.Status400BadRequest)
        {
            logger.LogWarning(
                "Payment Orchestrator request completed with client error status code {StatusCode}.",
                context.Response.StatusCode);
        }
        else
        {
            logger.LogInformation(
                "Payment Orchestrator request completed successfully with status code {StatusCode}.",
                context.Response.StatusCode);
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Unhandled exception reached Payment Orchestrator API boundary.");
        throw;
    }
}

/// <summary>
/// Entry-point marker for integration testing.
/// </summary>
public partial class Program
{
}
