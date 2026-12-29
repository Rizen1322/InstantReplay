using System.Net;
using Aura.Core.Hardware;
using Xunit;

namespace InstantReplay.Tests;

public sealed class DesktopDriverTests
{
    private static readonly GpuInfo Gpu = new("NVIDIA GeForce RTX 3070", "32.0.15.6603", "");
    private const string Models = """{"desktop":{"GeForce RTX 3070 Ti":42,"GeForce RTX 3070":933},"notebook":{"GeForce RTX 3070":{"id":"838"}}}""";
    private const string Driver = """{"IDS":[{"downloadInfo":{"Version":"567.10","DownloadURL":"https://download.nvidia.com/driver.exe"}}]}""";

    private sealed class FakeHttp(Func<Uri, string> response) : HttpMessageHandler
    {
        internal List<Uri> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(response(request.RequestUri!)) });
        }
    }

    [Theory]
    [InlineData("AMD Radeon RX 7900", "32.0.15.6603", DriverCheckIssue.UnsupportedAdapter)]
    [InlineData("NVIDIA GeForce RTX 3070", "", DriverCheckIssue.InstalledVersionUnknown)]
    public async Task Unsupported_GPU_and_missing_driver_do_not_try_the_network(string name, string installed, DriverCheckIssue expected)
    {
        using var handler = new FakeHttp(_ => throw new Exception("unexpected network call"));
        using var client = new HttpClient(handler);
        var result = await new NvidiaDriverService(client, TimeSpan.Zero).CheckAsync(new(name, installed, ""));
        Assert.Equal(expected, result.Issue);
        Assert.Null(result.Driver);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("", 933)]
    [InlineData(" Laptop GPU", 838)]
    public async Task Desktop_and_laptop_ids_are_resolved_without_partial_name_matches(string suffix, int id)
    {
        using var handler = new FakeHttp(uri => uri.Host == "raw.githubusercontent.com" ? Models : Driver);
        using var client = new HttpClient(handler);
        var result = await new NvidiaDriverService(client, TimeSpan.Zero).CheckAsync(Gpu with { Name = Gpu.Name + suffix });
        Assert.Null(result.Issue);
        Assert.True(result.Driver!.UpdateAvailable);
        Assert.Equal("566.03", result.Driver.InstalledVersion);
        Assert.Equal("567.10", result.Driver.LatestVersion);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains($"pfid={id}&", handler.Calls[^1].Query);
    }

    [Theory]
    [InlineData("timeout", DriverCheckIssue.Timeout, 4)]
    [InlineData("offline", DriverCheckIssue.Network, 4)]
    [InlineData("{", DriverCheckIssue.InvalidResponse, 4)]
    [InlineData("{}", DriverCheckIssue.InvalidResponse, 1)]
    [InlineData("""{"IDS":[]}""", DriverCheckIssue.NoCompatibleDriver, 1)]
    [InlineData("""{"IDS":[{"downloadInfo":{"Version":"600.00"}}]}""", DriverCheckIssue.InvalidResponse, 1)]
    [InlineData("""{"IDS":[{"downloadInfo":{"Version":"bad"}}]}""", DriverCheckIssue.InvalidResponse, 1)]
    public async Task Driver_lookup_reports_its_actual_error(string response, DriverCheckIssue expected, int attempts)
    {
        using var handler = new FakeHttp(uri => uri.Host == "raw.githubusercontent.com" ? Models : response switch
        {
            "timeout" => throw new TaskCanceledException(),
            "offline" => throw new HttpRequestException("offline"),
            _ => response
        });
        using var client = new HttpClient(handler);
        var result = await new NvidiaDriverService(client, TimeSpan.Zero).CheckAsync(Gpu);
        Assert.Equal(expected, result.Issue);
        Assert.Null(result.Driver);
        Assert.Equal(1 + attempts, handler.Calls.Count);
    }

    [Fact]
    public async Task Unknown_model_and_failed_data_download_are_distinct()
    {
        bool online = true;
        using var handler = new FakeHttp(_ => online ? Models : throw new HttpRequestException());
        using var client = new HttpClient(handler);
        var service = new NvidiaDriverService(client, TimeSpan.Zero);
        var unknown = await service.CheckAsync(Gpu with { Name = Gpu.Name + " Super" });
        Assert.Equal(DriverCheckIssue.ModelNotFound, unknown.Issue);
        Assert.Single(handler.Calls);
        online = false;
        Assert.Equal(DriverCheckIssue.Network, (await service.CheckAsync(Gpu)).Issue);
        Assert.Equal(4, handler.Calls.Count);
    }

    [Fact]
    public async Task Cancelling_a_driver_check_stops_retries()
    {
        using var stop = new CancellationTokenSource();
        using var handler = new FakeHttp(_ => { stop.Cancel(); throw new TaskCanceledException(); });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new NvidiaDriverService(client, TimeSpan.Zero).CheckAsync(Gpu, stop.Token));
        Assert.Single(handler.Calls);
    }
}
