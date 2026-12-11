using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using TransManagement.API.Middleware;
using TransManagement.Application;
using TransManagement.Infrastructure;
using TransManagement.Infrastructure.Chat;
using TransManagement.Infrastructure.Persistence;
using TransManagement.Infrastructure.Identity;
using TransManagement.API.Hubs;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' was not found.");

var jwtOptions = builder.Configuration
    .GetRequiredSection(JwtOptions.SectionName)
    .Get<JwtOptions>()
    ?? throw new InvalidOperationException("JWT configuration was not found.");

if (jwtOptions.SecretKey.Length < 32 || jwtOptions.SecretKey.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("JWT secret key must contain at least 32 characters and be stored securely.");
}

builder.Services.Configure<JwtOptions>(
    builder.Configuration.GetRequiredSection(JwtOptions.SectionName));
builder.Services.Configure<AiAssistantOptions>(
    builder.Configuration.GetSection(AiAssistantOptions.SectionName));
builder.Services.AddOptions<EmailOptions>()
    .Bind(builder.Configuration.GetSection(EmailOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.Host), "Email:Host is required.")
    .Validate(options => options.Port is > 0 and <= 65535, "Email:Port is invalid.")
    .ValidateOnStart();

builder.Services
    .AddDataProtection()
    .SetApplicationName("TransManagement")
    .PersistKeysToFileSystem(
        new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, ".keys")));

builder.Services.AddApplication();
builder.Services.AddInfrastructure(connectionString);

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtOptions.SecretKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var token = context.Request.Query["access_token"];
                var isSignalRRequest =
                    context.HttpContext.Request.Path.StartsWithSegments("/hubs/tracking") ||
                    context.HttpContext.Request.Path.StartsWithSegments("/hubs/chat");
                if (!string.IsNullOrWhiteSpace(token) && isSignalRRequest)
                    context.Token = token;
                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                var userIdValue = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                var securityStamp = context.Principal?.FindFirstValue("security_stamp");

                if (!Guid.TryParse(userIdValue, out var userId) || string.IsNullOrWhiteSpace(securityStamp))
                {
                    context.Fail("The access token is invalid.");
                    return;
                }

                var userManager = context.HttpContext.RequestServices
                    .GetRequiredService<UserManager<ApplicationUser>>();
                var user = await userManager.FindByIdAsync(userId.ToString());

                if (user is null ||
                    !user.IsActive ||
                    user.SecurityStamp != securityStamp ||
                    (user.LockoutEnd.HasValue && user.LockoutEnd > DateTimeOffset.UtcNow))
                {
                    context.Fail("The user account is unavailable.");
                }
            }
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddSignalR();

builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddHealthChecks();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "TransManagement API",
        Version = "v1",
        Description = "API for the transportation management system."
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter a valid JWT access token."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme
        {
            Reference = new OpenApiReference
            {
                Type = ReferenceType.SecurityScheme,
                Id = "Bearer"
            }
        }] = Array.Empty<string>()
    });
});

var app = builder.Build();

var loadedEmailOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<EmailOptions>>().Value;
app.Logger.LogInformation(
    "Email configuration loaded. Host={Host}, Port={Port}, STARTTLS={StartTls}, UsernameConfigured={UsernameConfigured}, SenderConfigured={SenderConfigured}, AppPasswordConfigured={AppPasswordConfigured}.",
    loadedEmailOptions.Host,
    loadedEmailOptions.Port,
    loadedEmailOptions.EnableSsl,
    !string.IsNullOrWhiteSpace(loadedEmailOptions.Username),
    !string.IsNullOrWhiteSpace(loadedEmailOptions.SenderEmail) || !string.IsNullOrWhiteSpace(loadedEmailOptions.Username),
    !string.IsNullOrWhiteSpace(loadedEmailOptions.AppPassword));

var autoMigrate = app.Configuration.GetValue<bool>("Database:AutoMigrate");
var seedDevData = app.Configuration.GetValue<bool>("Database:SeedDevelopmentData");
if (autoMigrate || (app.Environment.IsDevelopment() && seedDevData))
{
    await app.Services.InitializeDatabaseAsync(seedSampleData: seedDevData);
}

app.UseForwardedHeaders();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "TransManagement API v1");
        options.RoutePrefix = "swagger";
    });
}

if (!app.Configuration.GetValue<bool>("Http:DisableHttpsRedirection"))
{
    app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<TrackingHub>("/hubs/tracking");
app.MapHub<ChatHub>("/hubs/chat");
app.MapHealthChecks("/health");

app.Run();

public partial class Program;
