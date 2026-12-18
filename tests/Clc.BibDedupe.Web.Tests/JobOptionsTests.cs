using System.Text;
using Clc.BibDedupe.Web.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Clc.BibDedupe.Web.Tests;

[TestClass]
public class JobOptionsTests
{
    [TestMethod]
    [DataRow("null")]
    [DataRow("\"\"")]
    public void Invalid_scalars_cannot_silently_disable_jobs(string value)
    {
        using var services = Bind($$"""
            {
              "PairAssignmentCleanup": { "MinimumAssignmentAge": {{value}} },
              "DecisionBatchNotifications": { "Enabled": {{value}} }
            }
            """);

        FluentActions.Invoking(() => services.GetRequiredService<IOptions<PairAssignmentCleanupOptions>>().Value)
            .Should().Throw<InvalidOperationException>().WithMessage("*MinimumAssignmentAge*");
        FluentActions.Invoking(() => services.GetRequiredService<IOptions<DecisionBatchNotificationOptions>>().Value)
            .Should().Throw<InvalidOperationException>().WithMessage("*Enabled*");
    }

    [TestMethod]
    [DataRow("{}", 6, false)]
    [DataRow("""{"PairAssignmentCleanup":{"MinimumAssignmentAge":"02:00:00"},"DecisionBatchNotifications":{"Enabled":false}}""", 2, false)]
    [DataRow("""{"PairAssignmentCleanup":{"MinimumAssignmentAge":"00:00:00"},"DecisionBatchNotifications":{"Enabled":true}}""", 0, true)]
    public void Missing_and_explicit_values_are_distinct(string json, int hours, bool enabled)
    {
        using var services = Bind(json);

        services.GetRequiredService<IOptions<PairAssignmentCleanupOptions>>().Value.MinimumAssignmentAge
            .Should().Be(TimeSpan.FromHours(hours));
        services.GetRequiredService<IOptions<DecisionBatchNotificationOptions>>().Value.Enabled.Should().Be(enabled);
    }

    private static ServiceProvider Bind(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        var services = new ServiceCollection();
        services.AddJobOptions(configuration);
        return services.BuildServiceProvider();
    }
}
