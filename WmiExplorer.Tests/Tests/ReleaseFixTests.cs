using Moq;
using NUnit.Framework;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using WmiExplorer.Common.Enums;
using WmiExplorer.Common.Logging;
using WmiExplorer.Models;
using WmiExplorer.Presentation.ViewModels.Helpers;
using WmiExplorer.Presentation.ViewModels.Items;
using WmiExplorer.Presentation.ViewModels.Shared;
using WmiExplorer.Services;

namespace WmiExplorer.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
public class ReleaseFixTests
{
    [OneTimeSetUp]
    public void OneTimeSetup() => Log.ConfigureLogging();

    [Test]
    public void CacheTimestamp_RoundTripsAsUtc()
    {
        var now = DateTime.UtcNow;

        var parsed = CacheService.ParseTimestamp(now.ToString("o"));

        Assert.That(parsed, Is.EqualTo(now));
        Assert.That(parsed.Kind, Is.EqualTo(DateTimeKind.Utc));
    }

    [Test]
    public async Task Download_CanTakeLongerThanTheHttpTimeout()
    {
        using var client = new HttpClient(new SlowBodyHandler()) { Timeout = TimeSpan.FromMilliseconds(200) };
        var path = Path.GetTempFileName();
        try
        {
            await UpdateService.DownloadFileAsync(client, "http://localhost/update.zip", path);
            Assert.That(new FileInfo(path).Length, Is.EqualTo(3));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void CancelLoading_FollowsTheLoadState()
    {
        // Only the status and commands matter here, so the collaborators don't need to work
        var viewModel = new WmiClassViewModel(
            new WmiClass(new ManagementClass(@"root\cimv2", "Win32_Service", null)),
            (WmiNamespaceViewModel)RuntimeHelpers.GetUninitializedObject(typeof(WmiNamespaceViewModel)),
            Mock.Of<IWmiService>(),
            Mock.Of<IMessengerService>(),
            Mock.Of<IApplicationService>(),
            (SelectionManager)RuntimeHelpers.GetUninitializedObject(typeof(SelectionManager)));
        bool? canCancel = null;
        viewModel.CancelInstanceLoadCommand.CanExecuteChanged += (_, _) => canCancel = viewModel.CancelInstanceLoadCommand.CanExecute(null);

        viewModel.ItemStatus.LoadState = LoadState.Loading;
        Assert.That(canCancel, Is.True);

        viewModel.ItemStatus.LoadState = LoadState.Success;
        Assert.That(canCancel, Is.False);
    }

    [Test]
    public void SynchronousQuery_WhenCancelled_IsNotReportedAsTimeout()
    {
        using var service = new WmiService(Mock.Of<ICacheService>(), Mock.Of<ISettingsService>(s => s.OperationMode == WmiOperationMode.Synchronous));
        using var cts = new CancellationTokenSource();

        var query = service.ExecuteWmiQueryAsync(new ManagementScope(@"root\cimv2"), "SELECT * FROM meta_class", false, true, enableLogging: false, cts.Token);
        cts.Cancel();

        var ex = Assert.CatchAsync<OperationCanceledException>(() => query);
        Assert.That(ex!.Message, Does.Not.Contain("timed out"));
    }

    [Test]
    public void QueryResults_AreReleasedOnceTheCallerDropsThem([Values] WmiOperationMode mode)
    {
        using var service = new WmiService(Mock.Of<ICacheService>(), Mock.Of<ISettingsService>(s => s.OperationMode == mode));

        var references = QueryAndDrop(service);
        for (int i = 0; i < 10 && references.Any(r => r.IsAlive); i++)
        {
            Thread.Sleep(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That(references, Is.Not.Empty);
        // WMI may briefly hold on to the last object it delivered
        Assert.That(references.Count(r => r.IsAlive), Is.LessThanOrEqualTo(1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> QueryAndDrop(WmiService service) =>
        Task.Run(() => service.ExecuteWmiQueryAsync(new ManagementScope(@"root\cimv2"), "SELECT * FROM Win32_Service", false, false))
            .GetAwaiter().GetResult().Select(o => new WeakReference(o)).ToList();

    private sealed class SlowBodyHandler: HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream()) });
    }

    /// <summary>Returns three bytes, 200 ms apart.</summary>
    private sealed class SlowStream : MemoryStream
    {
        private int _remaining = 3;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining-- <= 0)
                return 0;
            await Task.Delay(200, cancellationToken);
            buffer.Span[0] = 1;
            return 1;
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            var buffer = new byte[1];
            while (await ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
                await destination.WriteAsync(buffer, cancellationToken);
        }
    }
}
