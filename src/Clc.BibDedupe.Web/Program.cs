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

            var bibDedupeConn = builder.Configuration.GetConnectionString("BibDedupeDb");

            builder.Services.AddBibDedupeConfiguration(builder.Configuration);
            builder.Services.AddBibDedupeDataServices(bibDedupeConn);
            builder.Services.AddBibDedupeCoreServices(builder.Configuration);
            builder.Services.AddBibDedupeAuthentication(builder.Configuration);
            builder.Services.AddBibDedupeAuthorization();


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
