using DeltaCrafter.Core.L0;
using DeltaCrafter.Core.L1;
using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace DeltaCrafter.Core.Tests;

public class UpdateDownloadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("DeltaCrafter-download-").FullName;
    private const string Setup = "DeltaCrafter-Setup-1.0.0.exe";
    private const string Url = "https://github.com/ixekico/DeltaCrafting/releases/download/v1.0.0/" + Setup;
    private static readonly byte[] Payload = Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251)).ToArray();
    private static readonly string Checksum = Convert.ToHexString(SHA256.HashData(Payload));
    private readonly UpdateInfo _info = new(new Version(0, 4, 0), new Version(1, 0, 0),
        "v1.0.0", true, "", Setup, Url, Url + ".sha256", Payload.Length);

    private sealed class DownloadHandler(string checksum) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsoluteUri switch
                {
                    Url => new ByteArrayContent(Payload),
                    Url + ".sha256" => new StringContent($"{checksum}  {Setup}"),
                    _ => throw new InvalidOperationException("意外的下载请求"),
                },
            });
    }

    private sealed class Reporter(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    [Fact]
    public async Task Verified_download_publishes_only_the_complete_installer()
    {
        using var client = new HttpClient(new DownloadHandler(Checksum));
        var unrelated = Path.Combine(_dir, "keep.txt");
        File.WriteAllText(unrelated, "保留");
        string setup = Path.Combine(_dir, Setup);
        var progress = new List<double>();
        var reporter = new Reporter(p =>
        {
            Assert.Equal(p == 1, File.Exists(setup));
            progress.Add(p);
        });

        string path = await new UpdateBrick(client).DownloadVerifiedSetupAsync(_info, _dir, reporter, default);

        Assert.Equal(setup, path);
        Assert.Equal(Payload, File.ReadAllBytes(path));
        Assert.Equal("保留", File.ReadAllText(unrelated));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
        Assert.Equal(1, progress.Last());
        Assert.True(progress.SequenceEqual(progress.Order()));
    }

    [Theory]
    [InlineData(0, "SHA-256")]
    [InlineData(1, "不完整")]
    [InlineData(-1, "超过")]
    public async Task Invalid_download_preserves_existing_file_and_cleans_up_partial(int offset, string reason)
    {
        using var client = new HttpClient(new DownloadHandler(offset == 0 ? new string('a', 64) : Checksum));
        string setup = Path.Combine(_dir, Setup);
        File.WriteAllText(setup, "原文件");
        var info = _info with { SetupBytes = Payload.Length + offset };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UpdateBrick(client).DownloadVerifiedSetupAsync(info, _dir, null, default));

        Assert.Contains(reason, error.Message);
        Assert.Equal("原文件", File.ReadAllText(setup));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Cancellation_during_transfer_removes_the_temporary_file()
    {
        using var client = new HttpClient(new DownloadHandler(Checksum));
        using var stop = new CancellationTokenSource();
        var reporter = new Reporter(_ => stop.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpdateBrick(client).DownloadVerifiedSetupAsync(_info, _dir, reporter, stop.Token));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
