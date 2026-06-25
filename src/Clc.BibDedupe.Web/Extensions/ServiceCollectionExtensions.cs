using System.Data;
using System.Security.Claims;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Authorization;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Options;
using Clc.BibDedupe.Web.Services;
using Clc.Polaris.Api;
using Clc.Polaris.Api.Configuration;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Web;

namespace Clc.BibDedupe.Web.Extensions
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddBibDedupeConfiguration(this IServiceCollection services, IConfiguration configuration)
        {
            IPapiSettings? papiConfig = configuration.GetSection("Papi").Get<PapiSettings>();

            if (papiConfig is null)
            {
                services.AddSingleton<IRecordLoader, TestFileRecordLoader>();
            }
            else
            {
                services
                    .AddSingleton(papiConfig)
                    .AddSingleton<IPapiClient, PapiClient>()
                    .AddSingleton<IRecordLoader, PapiRecordLoader>();
            }

            services.Configure<PairAssignmentCleanupOptions>(
                configuration.GetSection("PairAssignmentCleanup"));
            services.Configure<BibliographicRecordLinkOptions>(options =>
                options.UrlTemplate = configuration.GetValue<string>(BibliographicRecordLinkOptions.ConfigurationKey));
            services.Configure<DecisionBatchNotificationOptions>(configuration.GetSection(DecisionBatchNotificationOptions.SectionName));
            services.Configure<PostmarkOptions>(configuration.GetSection(PostmarkOptions.SectionName));
            services.AddSingleton<IPostmarkClientFactory, PostmarkClientFactory>();

            return services;
        }

        public static IServiceCollection AddBibDedupeDataServices(this IServiceCollection services, string? bibDedupeConn)
        {
            if (string.IsNullOrWhiteSpace(bibDedupeConn))
            {
                services
                    .AddSingleton<IBibDupePairRepository, TestFileBibDupePairRepository>()
                    .AddSingleton<IDecisionStore, SessionDecisionStore>()
                    .AddSingleton<IPairAssignmentStore, InMemoryPairAssignmentStore>()
                    .AddSingleton<IDecisionBatchTracker, InMemoryDecisionBatchTracker>()
                    .AddSingleton<IDecisionBatchHistoryService, InMemoryDecisionBatchHistoryService>()
                    .AddSingleton<IDecisionProcessingExecutor, NoOpDecisionProcessingExecutor>()
                    .AddSingleton<IEmailSender, NoOpEmailSender>();

                services.AddHangfire(configuration => configuration
                    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                    .UseSimpleAssemblyNameTypeSerializer()
                    .UseRecommendedSerializerSettings()
                    .UseMemoryStorage());
            }
            else
            {
                services
                    .AddScoped<IDbConnection>(sp => new SqlConnection(bibDedupeConn))
                    .AddScoped<IBibDupePairRepository, BibDupePairRepository>()
                    .AddScoped<IDecisionStore, SqlDecisionStore>()
                    .AddScoped<IPairAssignmentStore, SqlPairAssignmentStore>()
                    .AddScoped<IDecisionBatchTracker, SqlDecisionBatchTracker>()
                    .AddScoped<IDecisionBatchHistoryService, SqlDecisionBatchHistoryService>()
                    .AddScoped<IDecisionProcessingExecutor, SqlDecisionProcessingExecutor>()
                    .AddScoped<IEmailSender, PostmarkEmailSender>();

                services.AddHangfire(configuration => configuration
                    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                    .UseSimpleAssemblyNameTypeSerializer()
                    .UseRecommendedSerializerSettings()
                    .UseSqlServerStorage(bibDedupeConn, new SqlServerStorageOptions
                    {
                        PrepareSchemaIfNecessary = true
                    }));
            }

            services.AddHangfireServer();

            return services;
        }

        public static IServiceCollection AddBibDedupeCoreServices(this IServiceCollection services, IConfiguration configuration)
        {
            var authorizedUsers = configuration.GetSection("AuthorizedUsers").Get<string[]>();

            if (authorizedUsers is not null && authorizedUsers.Length > 0)
            {
                services.AddSingleton<IUserAuthorizationService>(new ListUserAuthorizationService(authorizedUsers));
            }
            else
            {
                services.AddSingleton<IUserAuthorizationService, SqlUserAuthorizationService>();
            }

            services
                .AddSingleton<IHttpContextAccessor, HttpContextAccessor>()
                .AddSingleton<ICurrentPairStore, SessionCurrentPairStore>()
                .AddSingleton<IPairFilterStore, SessionPairFilterStore>()
                .AddSingleton<IBibliographicLinkBuilder, BibliographicLinkBuilder>()
                .AddScoped<IUserRoleClaimsAugmenter, UserRoleClaimsAugmenter>();

            services.AddDistributedMemoryCache();
            services.AddSession();

            services
                .AddScoped<INextPairResolver, NextPairResolver>()
                .AddScoped<IReviewPageService, ReviewPageService>()
                .AddScoped<IPostDecisionNavigationService, PostDecisionNavigationService>()
                .AddScoped<IDecisionSubmissionService, DecisionSubmissionService>()
                .AddScoped<IDecisionBatchNotificationService, DecisionBatchNotificationService>()
                .AddTransient<DecisionProcessingJob>()
                .AddTransient<PairAssignmentCleanupJob>();

            return services;
        }

        public static IServiceCollection AddBibDedupeAuthentication(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
                .AddMicrosoftIdentityWebApp(configuration.GetSection("AzureAd"));

            services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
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

            services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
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

            return services;
        }

        public static IServiceCollection AddBibDedupeAuthorization(this IServiceCollection services)
        {
            services.AddSingleton<IAuthorizationHandler, AuthorizedUserHandler>();
            services.AddTransient<IClaimsTransformation, UserClaimsTransformation>();
            services.AddAuthorization(options =>
            {
                options.AddPolicy("AuthorizedUser", policy =>
                    policy.RequireAuthenticatedUser().AddRequirements(new AuthorizedUserRequirement()));
            });

            return services;
        }
    }
}
