using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using VigiShield.Application.Services;
using VigiShield.Common.Middleware;
using VigiShield.Infrastructure.Persistence;
using VigiShield.Infrastructure.Services;

var builder = WebApplication.CreateBuilder(args);

// Database
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));

// Running behind Nginx (TLS termination): trust X-Forwarded-For/Proto so the app
// sees the real client IP and the original https scheme (prevents redirect loops).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// JWT Authentication
var jwtSecret = builder.Configuration["Jwt:Secret"]!;
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ClockSkew = TimeSpan.Zero
        };
    });

builder.Services.AddAuthorization();

// CORS — Flutter app and web clients
builder.Services.AddCors(options =>
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

// HTTP client for MediaMTX API
builder.Services.AddHttpClient("mediamtx", c =>
{
    c.Timeout = TimeSpan.FromSeconds(5);
});

// Publisher keys must never follow a redirect to another origin.
builder.Services.AddHttpClient("whip", c => c.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseHeadersLength = 16,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    });
builder.Services.AddSingleton<WhipPublishService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WhipPublishService>());

// Application services
builder.Services.AddScoped<JwtService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<EventService>();
builder.Services.AddScoped<FaceService>();
builder.Services.AddScoped<ConfigService>();
builder.Services.AddScoped<SystemService>();
builder.Services.AddScoped<MediaMtxService>();
builder.Services.AddScoped<CameraService>();
// Panel de administración (vigishield.app/admin): servicios nuevos, aparte.
builder.Services.AddScoped<AdminService>();
builder.Services.AddSingleton<BloqueosService>();
// Retransmisión en vivo sin IA por la VM de Oracle (servicio nuevo, aparte).
builder.Services.AddSingleton<RelayOracleService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RelayOracleService>());
builder.Services.AddScoped<GrabacionesService>(); // grabaciones 24/7 de los hogares en Oracle
builder.Services.AddHttpClient("twilio", c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<VigiShield.Infrastructure.Services.TwilioVozService>();
builder.Services.AddHostedService<LlamadasEmergenciaService>();
builder.Services.AddScoped<CuentaService>();
builder.Services.AddScoped<AppleSignInService>();
builder.Services.AddScoped<LoginExternoService>();
builder.Services.AddScoped<ApnsService>();
builder.Services.AddScoped<PushService>();
builder.Services.AddScoped<EvidenciaService>();
builder.Services.AddSingleton<HostMetrics>();
builder.Services.AddHttpClient("admin-export", c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<CameraControlService>();
// Singleton: la cola de ordenes para el agente de cada casa vive en memoria
// del proceso, no en base de datos (una orden dura segundos).
builder.Services.AddSingleton<CameraAgentBroker>();
builder.Services.AddScoped<R2Service>();
builder.Services.AddHttpClient();
builder.Services.AddScoped<WhatsAppService>();
builder.Services.AddScoped<EmailService>();
builder.Services.AddScoped<FcmService>();

// Sync MediaMTX paths on startup (re-registers DirectRtsp cameras)
builder.Services.AddHostedService<MediaMtxStartupSync>();

builder.Services.AddControllers()
    .AddJsonOptions(opts =>
    {
        opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        opts.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

builder.Services.AddOpenApi();

var app = builder.Build();

// Ensure the avatar upload directory exists and is served regardless of whether
// a wwwroot folder shipped with the publish (avatars are user-uploaded at runtime).
var webRoot = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(Path.Combine(webRoot, "avatars"));

app.UseForwardedHeaders();

app.UseMiddleware<ExceptionHandlingMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(opts => opts.WithTitle("VigiShield API"));
}

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(webRoot),
});
app.UseCors();
if (!app.Environment.IsDevelopment()) app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<VigiShield.Common.Middleware.UltimaActividadMiddleware>();
app.UseMiddleware<VigiShield.Common.Middleware.BloqueoAdminMiddleware>();
app.MapControllers();

// Unauthenticated liveness probe for load balancers / monitoring / certbot.
app.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTime.UtcNow }));

app.Run();
