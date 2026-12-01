using Amazon.SimpleNotificationService;
using Bank.Withdrawals.Api;
using Bank.Withdrawals.Domain;
using Bank.Withdrawals.Events;
using Bank.Withdrawals.Options;
using Bank.Withdrawals.Persistence;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Never advertise the server software in responses.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);

// --- API plumbing -----------------------------------------------------------
builder.Services.AddControllers();     // Web API controllers (Controllers/); [ApiController] validates input
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();      // consistent RFC 9457 error bodies
builder.Services.AddExceptionHandler<DomainExceptionHandler>();

// --- Configuration (validated at startup, so a bad config fails fast) --------
builder.Services.AddOptions<WithdrawalLimitsOptions>().BindConfiguration(WithdrawalLimitsOptions.Section)
    .ValidateDataAnnotations()
    .Validate(o => o.MaxPerTransaction <= o.DailyLimit, "MaxPerTransaction cannot exceed DailyLimit.")
    .ValidateOnStart();
builder.Services.AddOptions<EventPublishingOptions>().BindConfiguration(EventPublishingOptions.Section)
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.Section)
    .ValidateDataAnnotations().ValidateOnStart();

// --- Infrastructure ---------------------------------------------------------
builder.Services.AddSingleton(new SqlConnectionFactory(
    builder.Configuration.GetConnectionString("Bank")
    ?? throw new InvalidOperationException("Connection string 'Bank' is missing.")));
builder.Services.AddDefaultAWSOptions(builder.Configuration.GetAWSOptions());   // region from config
builder.Services.AddAWSService<IAmazonSimpleNotificationService>();             // one shared, thread-safe client
builder.Services.AddSingleton(TimeProvider.System);                             // swappable clock for tests

// --- Application ------------------------------------------------------------
builder.Services.AddSingleton<IAccountRepository, AccountRepository>();
builder.Services.AddSingleton<IWithdrawalRepository, WithdrawalRepository>();
builder.Services.AddSingleton<IOutboxRepository, OutboxRepository>();
builder.Services.AddSingleton<WithdrawalMetrics>();
builder.Services.AddScoped<WithdrawalService>();
builder.Services.AddSingleton<IEventPublisher, SnsEventPublisher>();
builder.Services.AddHostedService<OutboxRelay>();

// --- Observability ----------------------------------------------------------
builder.Services.AddHealthChecks();
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddMeter(WithdrawalMetrics.MeterName))
    .WithTracing(t => t.AddAspNetCoreInstrumentation())
    .UseOtlpExporter();   // e.g. to the ADOT collector -> CloudWatch / X-Ray

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();                     // browsers must only ever reach the API over HTTPS
}

// Baseline security headers for an API that only returns JSON.
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
    headers["Referrer-Policy"] = "no-referrer";
    await next(context);
});

app.MapHealthChecks("/health");
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();                  // /openapi/v1.json
}
app.MapControllers();

await app.RunAsync();
