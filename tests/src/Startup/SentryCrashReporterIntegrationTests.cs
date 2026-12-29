using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace RuneshapePriceChecker.Tests.Startup;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SentryNativeCrashGroup
{
    public const string Name = "Sentry native crash tests";
}

[Collection(SentryNativeCrashGroup.Name)]
[Trait("Category", "NativeCrash")]
public sealed class SentryCrashReporterIntegrationTests
{
    private const string OfflineDsn = "http://0123456789abcdef0123456789abcdef@127.0.0.1:1/1";

    [Fact]
    public void OfflineEndpoint_DoesNotPreventNormalExecution()
    {
        var root = CreateTestRoot();
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var result = RunSimulator("no-crash", root, OfflineDsn);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Sentry enabled: True", result.Error, StringComparison.Ordinal);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Simulator took {stopwatch.Elapsed}.");
            Assert.Empty(FindDumps(root));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData("av-read")]
    [InlineData("av-write")]
    [InlineData("managed-unhandled")]
    public void FatalCrash_CreatesValidOfflineMinidump(string crashType)
    {
        var root = CreateTestRoot();
        try
        {
            var result = RunSimulator(crashType, root, OfflineDsn);
            var dump = Assert.Single(FindDumps(root));

            Assert.NotEqual(0, result.ExitCode);
            Assert.Equal("MDMP", ReadSignature(dump));
            Assert.True(new FileInfo(dump).Length > 0);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void HandledException_DoesNotCreateCrashReport()
    {
        var root = CreateTestRoot();
        try
        {
            var result = RunSimulator("handled", root, OfflineDsn);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Handled access violation", result.Error, StringComparison.Ordinal);
            Assert.Empty(FindDumps(root));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CachedCrash_IsRetriedWithAllAttachmentsOnNextStartup()
    {
        var root = CreateTestRoot();
        try
        {
            var crashed = RunSimulator("managed-recorded", root, OfflineDsn);
            Assert.NotEqual(0, crashed.ExitCode);
            Assert.Single(FindDumps(root));

            using var receiver = new LoopbackHttpReceiver();
            var retryDsn = $"http://0123456789abcdef0123456789abcdef@127.0.0.1:{receiver.Port}/1";
            var restarted = RunSimulator("no-crash", root, retryDsn);
            var request = await receiver.WaitForRequestAsync(TimeSpan.FromSeconds(10));
            var upload = Encoding.Latin1.GetString(DecodeRequestBody(request));

            Assert.Equal(0, restarted.ExitCode);
            Assert.Contains("Sentry enabled: True", restarted.Error, StringComparison.Ordinal);
            AssertCrashAttachments(upload);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManagedCrash_UploadsLatestAttachmentsImmediately()
    {
        var root = CreateTestRoot();
        try
        {
            using var receiver = new LoopbackHttpReceiver();
            var dsn = $"http://0123456789abcdef0123456789abcdef@127.0.0.1:{receiver.Port}/1";
            var crashed = RunSimulator("managed-recorded", root, dsn);
            var request = await receiver.WaitForRequestAsync(TimeSpan.FromSeconds(10));

            Assert.NotEqual(0, crashed.ExitCode);
            AssertCrashAttachments(Encoding.Latin1.GetString(DecodeRequestBody(request)));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static void AssertCrashAttachments(string upload)
    {
        Assert.Contains("MDMP", upload, StringComparison.Ordinal);
        Assert.Contains("simulator-log.txt", upload, StringComparison.Ordinal);
        Assert.Contains("simulator-context.json", upload, StringComparison.Ordinal);
        Assert.Contains("CrashSimulator latest diagnostic log", upload, StringComparison.Ordinal);
        Assert.Contains("CrashSimulator latest previous log", upload, StringComparison.Ordinal);
        Assert.Contains("{\"simulator\":\"latest\"}", upload, StringComparison.Ordinal);
        Assert.Contains("managed-crash.txt", upload, StringComparison.Ordinal);
        Assert.Contains("CrashSimulator managed unhandled exception", upload, StringComparison.Ordinal);
        Assert.Matches(@"\d{8}-\d{6}\.\d{3}-crash\.txt", upload);
    }

    private static SimulatorResult RunSimulator(string crashType, string root, string dsn)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "CrashSimulator.exe");
        Assert.True(File.Exists(executable), $"CrashSimulator was not found at {executable}.");
        Directory.CreateDirectory(root);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = crashType,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.Environment["SENTRY_TEST_ROOT"] = root;
        process.StartInfo.Environment["SENTRY_TEST_DSN"] = dsn;

        Assert.True(process.Start());
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"CrashSimulator did not exit for '{crashType}'.");
        }
        Task.WaitAll(outputTask, errorTask);
        Thread.Sleep(400);
        return new(process.ExitCode, outputTask.Result, errorTask.Result);
    }

    private static string CreateTestRoot() =>
        Path.Combine(Path.GetTempPath(), "RuneshapePriceChecker.Tests", Guid.NewGuid().ToString("N"));

    private static string[] FindDumps(string root) =>
        Directory.Exists(root) ? Directory.GetFiles(root, "*.dmp", SearchOption.AllDirectories) : [];

    private static string ReadSignature(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[4];
        _ = stream.Read(signature);
        return Encoding.ASCII.GetString(signature);
    }

    private static byte[] DecodeRequestBody(string request)
    {
        var headerEnd = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(headerEnd >= 0, "The Crashpad request did not contain complete HTTP headers.");
        var headers = request[..headerEnd];
        var body = Encoding.Latin1.GetBytes(request[(headerEnd + 4)..]);
        if (headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
            body = DecodeChunkedBody(body);
        if (!headers.Contains("Content-Encoding: gzip", StringComparison.OrdinalIgnoreCase)) return body;

        using var compressed = new MemoryStream(body);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var decompressed = new MemoryStream();
        gzip.CopyTo(decompressed);
        return decompressed.ToArray();
    }

    private static byte[] DecodeChunkedBody(byte[] body)
    {
        using var decoded = new MemoryStream();
        var offset = 0;
        while (offset < body.Length)
        {
            var lineLength = body.AsSpan(offset).IndexOf("\r\n"u8);
            Assert.True(lineLength >= 0, "The chunked Crashpad request contained an incomplete chunk header.");
            var sizeText = Encoding.ASCII.GetString(body, offset, lineLength).Split(';')[0];
            var size = int.Parse(sizeText, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            offset += lineLength + 2;
            if (size == 0) break;
            Assert.True(offset + size <= body.Length, "The chunked Crashpad request contained an incomplete chunk.");
            decoded.Write(body, offset, size);
            offset += size + 2;
        }
        return decoded.ToArray();
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private sealed record SimulatorResult(int ExitCode, string Output, string Error);

    private sealed class LoopbackHttpReceiver : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task<string> _requestTask;

        internal LoopbackHttpReceiver()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _requestTask = ReceiveAsync();
        }

        internal int Port { get; }

        internal async Task<string> WaitForRequestAsync(TimeSpan timeout) =>
            await _requestTask.WaitAsync(timeout);

        public void Dispose() => _listener.Dispose();

        private async Task<string> ReceiveAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var request = new MemoryStream();
            var buffer = new byte[8192];
            var headerEnd = -1;
            var contentLength = 0;
            var chunked = false;

            while (true)
            {
                var read = await stream.ReadAsync(buffer);
                if (read == 0) break;
                request.Write(buffer, 0, read);

                if (headerEnd < 0)
                {
                    var text = Encoding.Latin1.GetString(request.GetBuffer(), 0, checked((int)request.Length));
                    headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd >= 0)
                    {
                        foreach (var line in text[..headerEnd].Split("\r\n"))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                contentLength = int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                            else if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
                                     line.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                                chunked = true;
                        }
                        headerEnd += 4;
                    }
                }

                if (headerEnd >= 0 && contentLength > 0 && request.Length >= headerEnd + contentLength) break;
                if (headerEnd >= 0 && chunked &&
                    request.GetBuffer().AsSpan(headerEnd, checked((int)request.Length) - headerEnd).EndsWith("0\r\n\r\n"u8))
                    break;
            }

            var response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"u8.ToArray();
            await stream.WriteAsync(response);
            await stream.FlushAsync();
            return Encoding.Latin1.GetString(request.GetBuffer(), 0, checked((int)request.Length));
        }
    }
}
