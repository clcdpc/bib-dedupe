using Clc.Polaris.Api;
using Clc.Polaris.Api.Configuration;
using System.Data;
using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Options;
using Clc.BibDedupe.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Extensions;
using Hangfire;
using Hangfire.Dashboard;
using Hangfire.MemoryStorage;
using Hangfire.SqlServer;
using Microsoft.Extensions.DependencyInjection;

namespace Clc.BibDedupe.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            builder.Configuration
                .SetBasePath(builder.Environment.ContentRootPath)
                .AddJsonFile("Config/settings.json", optional: true, reloadOnChange: true)
                .AddJsonFile($"Config/settings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
                .AddEnvironmentVariables();

            IPapiSettings? papiConfig = builder.Configuration.GetSection("Papi").Get<PapiSettings>();

            if (papiConfig is null)
            {
                builder.Services.AddSingleton<IRecordLoader, TestFileRecordLoader>();
            }
            else
            {
                builder.Services
                    .AddSingleton(papiConfig)
                    .AddSingleton<IPapiClient, PapiClient>()
                    .AddSingleton<IRecordLoader, PapiRecordLoader>();
            }

            var bibDedupeConn = builder.Configuration.GetConnectionString("BibDedupeDb");

            builder.Services.Configure<PairAssignmentCleanupOptions>(
                builder.Configuration.GetSection("PairAssignmentCleanup"));
            builder.Services.Configure<BibliographicRecordLinkOptions>(options =>
                options.UrlTemplate = builder.Configuration.GetValue<string>(BibliographicRecordLinkOptions.ConfigurationKey));
            builder.Services.Configure<DecisionBatchNotificationOptions>(builder.Configuration.GetSection(DecisionBatchNotificationOptions.SectionName));
            builder.Services.Configure<PostmarkOptions>(builder.Configuration.GetSection(PostmarkOptions.SectionName));
            builder.Services.AddSingleton<IPostmarkClientFactory, PostmarkClientFactory>();

            if (string.IsNullOrWhiteSpace(bibDedupeConn))
            {
                builder.Services
                    .AddSingleton<IBibDupePairRepository, TestFileBibDupePairRepository>()
                    .AddSingleton<IDecisionStore, SessionDecisionStore>()
                    .AddSingleton<IPairAssignmentStore, InMemoryPairAssignmentStore>()
                    .AddSingleton<IDecisionBatchTracker, DisabledDecisionBatchTracker>()
                    .AddSingleton<IDecisionBatchHistoryService, DisabledDecisionBatchHistoryService>()
                    .AddSingleton<IDecisionProcessingExecutor, NoOpDecisionProcessingExecutor>()
                    .AddSingleton<IEmailSender, NoOpEmailSender>();

                builder.Services.AddHangfire(configuration => configuration
                    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                    .UseSimpleAssemblyNameTypeSerializer()
                    .UseRecommendedSerializerSettings()
                    .UseMemoryStorage());
            }
            else
            {
                // Closing the worker connection must end the SQL session even if execution is interrupted.
                var processingConnection = new SqlConnectionStringBuilder(bibDedupeConn) { Pooling = false }.ConnectionString;
                builder.Services
                    .AddScoped<IDbConnection>(sp => new SqlConnection(bibDedupeConn))
                    .AddScoped(_ => new SqlConnection(processingConnection))
                    .AddScoped<IBibDupePairRepository, BibDupePairRepository>()
                    .AddScoped<IDecisionStore, SqlDecisionStore>()
                    .AddScoped<IDeletionReviewFlagStore, SqlDeletionReviewFlagStore>()
                    .AddScoped<IPairAssignmentStore, SqlPairAssignmentStore>()
                    .AddScoped<IDecisionBatchTracker, SqlDecisionBatchTracker>()
                    .AddScoped<IDecisionBatchHistoryService, SqlDecisionBatchHistoryService>()
                    .AddScoped<IDecisionProcessingExecutor>(sp => new SqlDecisionProcessingExecutor(sp.GetRequiredService<SqlConnection>()))
                    .AddScoped<IEmailSender, PostmarkEmailSender>();

                builder.Services.AddHangfire(configuration => configuration
                    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                    .UseSimpleAssemblyNameTypeSerializer()
                    .UseRecommendedSerializerSettings()
                    .UseSqlServerStorage(bibDedupeConn, new SqlServerStorageOptions
                    {
                        PrepareSchemaIfNecessary = true
                    }));
            }

            builder.Services.AddHangfireServer();

            var authorizedUsers = builder.Configuration.GetSection("AuthorizedUsers").Get<string[]>();

            if (authorizedUsers is not null && authorizedUsers.Length > 0)
            {
                builder.Services.AddSingleton<IUserAuthorizationService>(new ListUserAuthorizationService(authorizedUsers));
            }
            else
            {
                builder.Services.AddSingleton<IUserAuthorizationService, SqlUserAuthorizationService>();
            }

            builder.Services
                .AddSingleton<IHttpContextAccessor, HttpContextAccessor>()
                .AddSingleton<ICurrentPairStore, SessionCurrentPairStore>()
                .AddSingleton<IPairFilterStore, SessionPairFilterStore>()
                .AddSingleton<IBibliographicLinkBuilder, BibliographicLinkBuilder>()
                .AddScoped<IUserRoleClaimsAugmenter, UserRoleClaimsAugmenter>();

            builder.Services
                .AddScoped<INextPairResolver, NextPairResolver>()
                .AddScoped<IReviewPageService, ReviewPageService>()
                .AddScoped<IPostDecisionNavigationService, PostDecisionNavigationService>()
                .AddScoped<IDecisionSubmissionService, DecisionSubmissionService>()
                .AddScoped<IDecisionBatchNotificationService, DecisionBatchNotificationService>()
                .AddTransient<DecisionProcessingJob>()
                .AddTransient<PairAssignmentCleanupJob>();

            builder.Services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
                .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"));

            builder.Services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                var previousRedirect = options.Events.OnRedirectToIdentityProvider;

                options.Events.OnRedirectToIdentityProvider = async context =>
                {
                    if (previousRedirect is not null)
                    {
                        await previousRedirect(context);
                    }

                    if (context.Properties?.Items.TryGetValue("prompt", out var prompt) == true)
                    {
                        context.ProtocolMessage.Prompt = prompt;
                    }
                };

            });

            builder.Services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            {
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    string? userName = null;
                    var principal = context.HttpContext.User;

                    if (principal?.Identity?.IsAuthenticated == true)
                    {
                        userName = principal.GetEmail();

                        if (string.IsNullOrEmpty(userName))
                        {
                            userName = principal.FindFirst(ClaimTypes.Upn)?.Value ??
                                       principal.FindFirst(ClaimTypes.Name)?.Value ??
                                       principal.Identity?.Name;
                        }
                    }

                    context.HttpContext.Session.SetAuthMessage(
                        "You are not authorized to access this application.",
                        userName);
                    context.Response.Redirect("/");
                    return Task.CompletedTask;
                };
            });

            builder.Services.AddDistributedMemoryCache();
            builder.Services.AddSession();

            builder.Services.AddSingleton<IAuthorizationHandler, AuthorizedUserHandler>();
            builder.Services.AddTransient<IClaimsTransformation, UserClaimsTransformation>();
            builder.Services.AddAuthorization(options =>
            {
                options.AddPolicy("AuthorizedUser", policy =>
                    policy.RequireAuthenticatedUser().AddRequirements(new AuthorizedUserRequirement()));
            });


            // Add services to the container.
            builder.Services.AddControllersWithViews()
                .AddMicrosoftIdentityUI();

            var app = builder.Build();

            using (var scope = app.Services.CreateScope())
            {
                var recurringJobs = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
                recurringJobs.AddOrUpdate<PairAssignmentCleanupJob>(
                    "pair-assignment-cleanup",
                    job => job.CleanupAsync(),
                    Cron.Daily(3));
            }

            // Configure the HTTP request pipeline.
            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Home/Error");
                // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHsts();
            }

            app.UseHttpsRedirection();
            app.UseStaticFiles();

            app.UseRouting();

            app.UseSession();

            app.UseAuthentication();
            app.Use(PendingCountChallenge.HandleAsync);
            app.UseAuthorization();

            app.MapHangfireDashboard("/hangfire", new DashboardOptions
            {
                Authorization = new[] { new HangfireDashboardAuthorizationFilter() }
            });

            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }
    }
}
