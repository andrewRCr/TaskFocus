using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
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
                options.UseSqlServer(connectionString).AddInterceptors(connectionRetry));
            builder.Services.AddDatabaseDeveloperPageExceptionFilter();

            builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
                {
                    options.SignIn.RequireConfirmedAccount = true;
                    options.SignIn.RequireConfirmedEmail = true;
                    options.Stores.MaxLengthForKeys = 128; // match the existing Identity schema
                })
                .AddEntityFrameworkStores<ApplicationDbContext>()
                .AddDefaultTokenProviders();

            builder.Services.AddControllersWithViews();
            builder.Services.AddHealthChecks();
            bool enforceSessions = builder.Configuration.GetValue<bool>("SessionValidation:Enabled");
            if (enforceSessions)
            {
                builder.Services.AddSingleton(TimeProvider.System);
                builder.Services.AddSingleton<VersionedJwtKeys>();
                builder.Services.AddScoped<AccountSessions>();
                builder.Services.AddScoped<SessionBearerEvents>();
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
            if (builder.Configuration.GetValue<bool>("EmailProjection:Enabled"))
                builder.Services.AddHostedService<EmailProjectionWorker>();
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

            if (enforceSessions)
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
                app.UseExceptionHandler("/Home/Error");
                // the default HSTS value is 30 days; see https://aka.ms/aspnetcore-hsts
                app.UseHsts();
            }

            app.UseHealthChecks("/health");
            if (enforceSessions)
            {
                var keys = app.Services.GetRequiredService<VersionedJwtKeys>();
                _ = keys.IsAvailable;
                app.MapGet("/ready", () => keys.IsAvailable ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).ShortCircuit();
            }
            app.UseHttpsRedirection();
            app.UseCors("OpenCorsPolicy");
            app.UseStaticFiles();

            app.UseRouting();

            app.UseAuthentication();
            app.UseAuthorization();

            app.UseSwagger();
            app.UseSwaggerUI(x =>
            {
                x.RoutePrefix = ""; // launch directly into Swagger
                x.SwaggerEndpoint("/swagger/v1/swagger.json", "TaskFocus API v1");
            });

            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }
    }
}
