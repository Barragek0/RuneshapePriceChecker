using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Startup;

var crashType = args.Length > 0 ? args[0].ToLowerInvariant() : "";

Console.Error.WriteLine($"CrashSimulator: triggering '{crashType}'");
Console.Error.WriteLine($"Base: {AppContext.BaseDirectory}");
Console.Error.WriteLine($"Logs: {Path.Combine(AppContext.BaseDirectory, "logs")}");

// The simulator deliberately triggers failures. Child processes inherit this error
// mode, keeping Windows error dialogs from blocking unattended crash tests.
_ = SetErrorMode(0x0002);

CrashLogger.PrepareSession();
AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
{
    CrashLogger.WriteCrash("CrashSimulator unhandled exception", eventArgs.ExceptionObject as Exception);
};
var sentryRoot = Environment.GetEnvironmentVariable("SENTRY_TEST_ROOT") ?? SentryPaths.RootDirectory;
var logPath = Path.Combine(sentryRoot, "simulator-log.txt");
var contextPath = Path.Combine(sentryRoot, "simulator-context.json");
var databasePath = Path.Combine(sentryRoot, "database");
var handlerPath = Path.Combine(sentryRoot, "crashpad_handler.exe");
Directory.CreateDirectory(sentryRoot);
File.WriteAllText(logPath, "CrashSimulator diagnostic log\n");
File.WriteAllText(contextPath, "{\"simulator\":true}\n");
var dsn = Environment.GetEnvironmentVariable("SENTRY_TEST_DSN") ?? string.Empty;
if (crashType == "tesseract-first")
    InitializeTesseract();
var reporter = SentryCrashReporter.Start(new SentryCrashReporterOptions(
    !string.IsNullOrWhiteSpace(dsn), dsn, "crash-simulator@1.0.0", "test",
    databasePath,
    handlerPath,
    logPath, logPath + ".previous", CrashLogger.CurrentManagedCrashPath, contextPath));
CrashLogger.CrashReportWritten = reporter.AttachCrashReport;
Console.Error.WriteLine($"Sentry enabled: {reporter.IsEnabled}");

// Flush so all output up to the crash point is visible
Console.Error.Flush();

switch (crashType)
{
    case "sentry-first":
        InitializeTesseract();
        goto case "tesseract-first";

    case "tesseract-first":
        reporter.Dispose();
        return reporter.IsEnabled ? 0 : 1;

    case "access-violation-read":
    case "av-read":
        Marshal.ReadByte(IntPtr.Zero);
        break;

    case "access-violation-write":
    case "av-write":
        unsafe { *(int*)0 = 42; }
        break;

    case "stack-overflow":
    case "stack":
        Recurse(0);
        break;

    case "managed-unhandled":
        throw new InvalidOperationException("CrashSimulator managed unhandled exception");

    case "managed-recorded":
        File.WriteAllText(logPath, "CrashSimulator latest diagnostic log\n");
        File.WriteAllText(logPath + ".previous", "CrashSimulator latest previous log\n");
        File.WriteAllText(contextPath, "{\"simulator\":\"latest\"}\n");
        try { throw new InvalidOperationException("CrashSimulator managed unhandled exception"); }
        catch (Exception ex)
        {
            CrashLogger.WriteCrash("CrashSimulator caught before rethrow", ex);
            throw;
        }

    case "fail-fast":
        Environment.FailFast("CrashSimulator fail-fast exception");
        break;

    case "handled":
        try { Marshal.ReadByte(IntPtr.Zero); }
        catch (AccessViolationException) { Console.Error.WriteLine("Handled access violation"); }
        reporter.Dispose();
        return 0;

    case "no-crash":
        reporter.Dispose();
        return 0;

    default:
        Console.Error.WriteLine("Usage: CrashSimulator <crash-type>");
        Console.Error.WriteLine("  crash-type: av-read | av-write | stack | managed-unhandled | fail-fast | handled | no-crash");
        return 1;
}

Console.Error.WriteLine("ERROR: No crash occurred (unexpected)");
reporter.Dispose();
return 1;

[DllImport("kernel32.dll")]
static extern uint SetErrorMode(uint mode);

static void InitializeTesseract()
{
    using var engine = new NativeTesseractEngine(TesseractBootstrapper.ResolveTessDataPath(), "eng");
    Console.Error.WriteLine("Tesseract initialized");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Recurse(int depth)
{
    Span<byte> stackFrame = stackalloc byte[512];
    stackFrame[0] = (byte)(depth & 0xFF);
    Recurse(depth + 1);
}
