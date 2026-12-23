using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.SqlClient;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using TaskFocusAPI.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using TaskFocusAPI.Data;
using TaskFocusAPI.Services;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Utilities;

namespace TaskFocusAPI
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // add services to the container
            var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") 
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
            var connectionRetry = new SqlConnectionRetryInterceptor();
            builder.Services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(connectionString).AddInterceptors(connectionRetry).ConfigureWarnings(warnings =>
                    warnings.Ignore(CoreEventId.SaveChangesFailed, CoreEventId.QueryIterationFailed, RelationalEventId.CommandError)));
            builder.Services.AddDatabaseDeveloperPageExceptionFilter();

            bool signInEnabled = builder.Configuration.GetValue<bool>("SignIn:Enabled");
            bool demoEnabled = signInEnabled && builder.Configuration.GetValue<bool>("Demo:Enabled");
            builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
                {
                    options.User.RequireUniqueEmail = signInEnabled;
                    options.SignIn.RequireConfirmedAccount = true;
                    options.SignIn.RequireConfirmedEmail = true;
                    options.Stores.MaxLengthForKeys = 128; // match the existing Identity schema
                })
                .AddEntityFrameworkStores<ApplicationDbContext>()
                .AddDefaultTokenProviders();

            builder.Services.AddControllers();
            builder.Services.AddHealthChecks();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddScoped<DemoWorkspaces>();
            builder.Services.AddHostedService<DemoCleanupWorker>();
            if (demoEnabled) DemoRequests.AddLimits(builder.Services);
            if (signInEnabled)
            {
                builder.Services.AddSingleton<VersionedJwtKeys>();
                builder.Services.AddHostedService(services => services.GetRequiredService<VersionedJwtKeys>());
                builder.Services.AddScoped<AccountSessions>();
                builder.Services.AddScoped<SessionBearerEvents>();
                builder.Services.AddScoped<EmailChangeService>();
                builder.Services.AddHostedService<EmailProjectionWorker>();
            }

            builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
            {
                options.TokenLifespan = TimeSpan.FromHours(10);
            });

            builder.Services.AddCors(policy =>
            {
                policy.AddPolicy("OpenCorsPolicy", opt =>
                    opt.AllowAnyOrigin()
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                );
            });

            // internal services
            builder.Services.AddKeyedSingleton<string>("AppUrl", (services, _) =>
            {
                string? configuredUrl = services.GetRequiredService<IConfiguration>()["AppUrl"];
                if (!services.GetRequiredService<IHostEnvironment>().IsDevelopment() &&
                    (!Uri.TryCreate(configuredUrl, UriKind.Absolute, out var appUrl) || appUrl.Scheme != Uri.UriSchemeHttps))
                {
                    throw new InvalidOperationException("AppUrl must be an absolute HTTPS URL outside Development.");
                }

                return configuredUrl?.TrimEnd('/') ?? string.Empty;
            });
            builder.Services.AddSingleton<IJwtKeyProvider, JwtKeyProvider>();
            builder.Services.AddScoped<Registration>();
            builder.Services.AddScoped<EmailProjection>();
            builder.Services.Configure<RegistrationOptions>(options => options.Enabled = signInEnabled);
            builder.Services.AddTransient<IEmailSender, EmailSender>();
            builder.Services.AddTransient<IUserData, UserData>();
            builder.Services.AddTransient<ITaskData, TaskData>();
            builder.Services.AddTransient<IProjectData, ProjectData>();
            builder.Services.AddTransient<IContextData, ContextData>();
            builder.Services.AddTransient<ISqlDataAccess, SqlDataAccess>();

            builder.Services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "JwtBearer";
                options.DefaultChallengeScheme = "JwtBearer";
            })
                .AddJwtBearer("JwtBearer");
            builder.Services.AddOptions<JwtBearerOptions>("JwtBearer")
                .Configure<IJwtKeyProvider>((options, keys) =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKeyResolver = (_, _, _, _) => new[] { keys.SigningKey },
                        ValidateIssuer = false,
                        ValidateAudience = false,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.FromMinutes(5)
                    };
                });

            if (signInEnabled)
            {
                builder.Services.AddOptions<JwtBearerOptions>("JwtBearer")
                    .Configure<VersionedJwtKeys>((options, keys) =>
                    {
                        options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, id, _) => keys.Resolve(id);
                        options.TokenValidationParameters.TryAllIssuerSigningKeys = false;
                        options.TokenValidationParameters.ValidAlgorithms = [VersionedJwtKeys.Algorithm];
                        options.EventsType = typeof(SessionBearerEvents);
                    });
            }

            builder.Services.AddSwaggerGen(setup =>
            {
                setup.SwaggerDoc(
                    "v1",
                    new OpenApiInfo
                    {
                        Title = "TaskFocus API",
                        Version = "v1",
                    });
            });

            var app = builder.Build();

            // validate and bind the URL before requests can generate account links
            _ = app.Services.GetRequiredKeyedService<string>("AppUrl");

            // configure the HTTP request pipeline
            if (app.Environment.IsDevelopment())
            {
                app.UseMigrationsEndPoint();
            }
            else
            {
                app.UseExceptionHandler(error =>
                {
                    // headers set before the failure are cleared, HSTS among them. CORS adds its own as the response starts.
                    error.UseHsts();
                    error.Run(context => Results.Problem().ExecuteAsync(context));
                });
                // the default HSTS value is 30 days; see https://aka.ms/aspnetcore-hsts
                app.UseHsts();
            }

            app.UseHealthChecks("/health");
            if (signInEnabled)
            {
                var keys = app.Services.GetRequiredService<VersionedJwtKeys>();
                keys.WarmUp();
                var readinessKey = Encoding.UTF8.GetBytes(builder.Configuration["SessionValidation:ReadinessKey"] ?? "");
                app.MapGet("/ready", (HttpRequest request) =>
                {
                    if (readinessKey.Length == 0 || !CryptographicOperations.FixedTimeEquals(readinessKey,
                        Encoding.UTF8.GetBytes(request.Headers["X-Readiness-Key"].ToString())))
                        return Results.NotFound();
                    return keys.IsAvailable ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }).ShortCircuit();
            }
            app.UseHttpsRedirection();
            app.UseCors("OpenCorsPolicy");

            app.UseRouting();

            app.Use(async (context, next) =>
            {
                var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
                try { await next(context); }
                catch (Exception ex) when (action is { ControllerName: "User" or "Token" }
                    && !(ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested))
                {
                    var number = FindSqlException(ex) is { } sql ? $", SQL {sql.Number}" : "";
                    throw new InvalidOperationException($"Account action {action.ActionName} failed for user {context.User.FindFirstValue(ClaimTypes.NameIdentifier)} ({ex.GetType().Name}{number}).");
                }
            });

            if (signInEnabled)
            {
                app.Use(async (context, next) =>
                {
                    // desktop password follow-ups must complete before account or bearer validation
                    var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
                    if (HttpMethods.IsPost(context.Request.Method) && context.Request.Headers.ContainsKey("Authorization")
                        && action?.ControllerTypeInfo.AsType() == typeof(UserController)
                        && action.ActionName == nameof(UserController.CheckPasswordValid))
                    {
                        await context.Response.WriteAsJsonAsync(false, context.RequestAborted);
                        return;
                    }
                    await next(context);
                });
            }
            if (demoEnabled)
            {
                app.MapPost("/api/demo", (DemoStart request, DemoWorkspaces demos, HttpContext context) =>
                    demos.StartAsync(request, context)).WithName(DemoRequests.EndpointName);
                app.UseRateLimiter();
            }
            app.UseAuthentication();
            app.Use(DemoRequests.LimitBodyAsync);
            app.UseAuthorization();

            app.UseSwagger();
            app.UseSwaggerUI(x =>
            {
                x.RoutePrefix = ""; // launch directly into Swagger
                x.SwaggerEndpoint("/swagger/v1/swagger.json", "TaskFocus API v1");
            });

            app.MapControllers();

            app.Run();
        }

        private static SqlException? FindSqlException(Exception? error)
        {
            while (error is not null and not SqlException)
                error = error.InnerException;
            return error as SqlException;
        }
    }
}
