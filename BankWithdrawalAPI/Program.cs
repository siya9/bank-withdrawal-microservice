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

// --- API plumbing -----------------------------------------------------------
builder.Services.AddControllers();     // Web API controllers (Controllers/); [ApiController] validates input
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();      // consistent RFC 9457 error bodies
builder.Services.AddExceptionHandler<DomainExceptionHandler>();

// --- Configuration (validated at startup, so a bad config fails fast) --------
builder.Services.AddOptions<WithdrawalLimitsOptions>().BindConfiguration(WithdrawalLimitsOptions.Section)
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<EventPublishingOptions>().BindConfiguration(EventPublishingOptions.Section)
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.Section)
    .ValidateDataAnnotations().ValidateOnStart();

// --- Infrastructure ---------------------------------------------------------
Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;   // snake_case columns -> PascalCase
builder.Services.AddSingleton(new SqlConnectionFactory(
    builder.Configuration.GetConnectionString("Bank")
    ?? throw new InvalidOperationException("Connection string 'Bank' is missing.")));
builder.Services.AddDefaultAWSOptions(builder.Configuration.GetAWSOptions());   // region from config
builder.Services.AddAWSService<IAmazonSimpleNotificationService>();             // one shared, thread-safe client
builder.Services.AddSingleton(TimeProvider.System);                             // swappable clock for tests

// --- Application ------------------------------------------------------------
builder.Services.AddSingleton<AccountRepository>();
builder.Services.AddSingleton<WithdrawalRepository>();
builder.Services.AddSingleton<OutboxRepository>();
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
app.MapHealthChecks("/health");
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();                  // /openapi/v1.json
}
app.MapControllers();

app.Run();
