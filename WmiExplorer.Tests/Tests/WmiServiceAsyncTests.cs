using Moq;
using NUnit.Framework;
using System.Management;
using WmiExplorer.Common.Enums;
using WmiExplorer.Common.Helpers;
using WmiExplorer.Common.Logging;
using WmiExplorer.Services;

namespace WmiExplorer.Tests;

[TestFixture]
public class WmiServiceAsyncTests
{
    [OneTimeSetUp]
    public void OneTimeSetup() => Log.ConfigureLogging();

    private static WmiService CreateService(WmiOperationMode mode) =>
        new(Mock.Of<ICacheService>(), Mock.Of<ISettingsService>(s => s.OperationMode == mode));

    [Test]
    public void Query_WithoutAnyCallback_TimesOut()
    {
        using var service = CreateService(WmiOperationMode.Asynchronous);

        // Starting nothing looks the same as a firewall dropping every callback
        Assert.ThrowsAsync<TimeoutException>(() =>
            service.PerformWmiOperationAsync(_ => { }, CancellationToken.None, TimeSpan.FromMilliseconds(100)));
    }

    [Test]
    public void Query_WithoutAnyCallback_CanBeCancelled()
    {
        using var service = CreateService(WmiOperationMode.Asynchronous);
        using var cts = new CancellationTokenSource(100);

        Assert.CatchAsync<OperationCanceledException>(() =>
            service.PerformWmiOperationAsync(_ => { }, cts.Token, TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task GetChildNamespaces_ReturnsNamespaces([Values] WmiOperationMode mode)
    {
        using var service = CreateService(mode);

        var namespaces = await service.GetChildNamespacesAsync(new ManagementScope("root"));

        Assert.That(namespaces.Select(n => n["Name"].ToString()), Does.Contain("cimv2").IgnoreCase);
    }

    [Test]
    public async Task GetMof_HonorsAmendedQualifiers([Values] WmiOperationMode mode)
    {
        using var service = CreateService(mode);
        using var source = new ManagementClass(@"root\cimv2", "Win32_Process", null);

        var plain = await WmiServiceHelpers.GetMofAsync(service, source, useAmendedQualifiers: false);
        var amended = await WmiServiceHelpers.GetMofAsync(service, source, useAmendedQualifiers: true);

        Assert.That(plain, Does.Contain("class Win32_Process"));
        Assert.That(amended, Has.Length.GreaterThan(plain.Length));
        Assert.That(source.Options.UseAmendedQualifiers, Is.False);
    }

    [Test]
    public void RefreshInstance_ThatNoLongerExists_ReportsTheError()
    {
        using var service = CreateService(WmiOperationMode.Asynchronous);
        using var missing = new ManagementObject(@"root\cimv2", "Win32_Service.Name=\"NoSuchService\"", null);

        Assert.CatchAsync<ManagementException>(() => service.RefreshInstanceAsync(missing));
    }
}
