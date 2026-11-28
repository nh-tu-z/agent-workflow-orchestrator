using Orchestrator.Api.Endpoints;
using Orchestrator.Api.Middleware;
using Orchestrator.Application;
using Orchestrator.Infrastructure;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// 1. Cloud-Native Service Defaults (OpenTelemetry, HealthChecks, Resilience)
builder.AddServiceDefaults();

// 2. Register Clean Architecture + Vertical Slice Layers
builder.Services.AddApplication();
builder.Services.AddInfrastructure();

// 3. RFC 9457 ProblemDetails & Global Exception Handler
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// 4. OpenAPI / Swagger & REPR Endpoints Discovery
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddEndpoints(typeof(Program).Assembly);

// 5. Explicit CORS Policy for Next.js Agent Workflow Portal
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:3000", "http://127.0.0.1:3000"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowPortalOrigin", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseCors("AllowPortalOrigin");

// Expose OpenAPI JSON at /openapi/v1.json and Scalar API Reference at /scalar/v1
app.UseSwagger(options =>
{
    options.RouteTemplate = "openapi/{documentName}.json";
});
app.MapScalarApiReference();

// Map Aspire HealthChecks (/health, /alive)
app.MapDefaultEndpoints();

// Map Versioned API Root Group (/api/v1) - Auth Seam ready for .RequireAuthorization() in Phase 002+
var apiV1 = app.MapGroup("/api/v1");
app.MapEndpoints(apiV1);

app.Run();

public partial class Program;
