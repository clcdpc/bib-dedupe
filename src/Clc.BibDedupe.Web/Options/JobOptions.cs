namespace Clc.BibDedupe.Web.Options;

public static class JobOptions
{
    public static void AddJobOptions(this IServiceCollection services, IConfiguration configuration)
    {
        Bind<PairAssignmentCleanupOptions>("PairAssignmentCleanup", nameof(PairAssignmentCleanupOptions.MinimumAssignmentAge));
        Bind<DecisionBatchNotificationOptions>(DecisionBatchNotificationOptions.SectionName, nameof(DecisionBatchNotificationOptions.Enabled));

        void Bind<T>(string sectionName, string key) where T : class
        {
            var section = configuration.GetSection(sectionName);
            services.Configure<T>(section).PostConfigure<T>(_ =>
            {
                // .NET 10 binds JSON null to zero/false, silently disabling the job.
                // Only an omitted key should inherit the option's default.
                if (section.GetChildren().Any(child =>
                    child.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && child.Value is null))
                {
                    throw new InvalidOperationException($"Configuration value '{sectionName}:{key}' cannot be null.");
                }
            });
        }
    }
}
