using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Relay.Tests.Infrastructure;

if (args.Length != 2 || !string.Equals(args[0], "--report", StringComparison.Ordinal))
{
    Console.Error.WriteLine("Usage: TestLabEicarRunner.exe --report <report-path>");
    return 2;
}

if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
{
    Console.Error.WriteLine("The EICAR test runner requires Windows x64.");
    return 2;
}

var reportPath = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);

var suite = new InfrastructureTests();
var tests = new (string Name, Func<Task> Run)[]
{
    (nameof(InfrastructureTests.RelayShield_DetectsKnownEicarArchive), suite.RelayShield_DetectsKnownEicarArchive),
    (nameof(InfrastructureTests.RelayShield_FullScanDetectsKnownEicarArchive), suite.RelayShield_FullScanDetectsKnownEicarArchive),
    (nameof(InfrastructureTests.RelayShield_RealArchiveScanReturnsRecordedResult), suite.RelayShield_RealArchiveScanReturnsRecordedResult)
};
var results = new List<TestResult>(tests.Length);

foreach (var test in tests)
{
    var stopwatch = Stopwatch.StartNew();
    try
    {
        await test.Run();
        results.Add(new TestResult(test.Name, "PASS", stopwatch.ElapsedMilliseconds, null));
        Console.WriteLine("PASS " + test.Name);
    }
    catch (Exception exception)
    {
        results.Add(new TestResult(test.Name, "FAIL", stopwatch.ElapsedMilliseconds, exception.ToString()));
        Console.Error.WriteLine("FAIL " + test.Name + ": " + exception.Message);
    }
}

var passed = results.Count(result => result.Outcome == "PASS");
var failed = results.Count - passed;
var report = new RunnerReport(
    failed == 0 ? "PASS" : "FAIL",
    "win-x64",
    Environment.Version.ToString(),
    results,
    DateTimeOffset.UtcNow);
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(reportPath, json, new UTF8Encoding(false));

Console.WriteLine($"Result: {report.Result}; passed={passed}; failed={failed}; report={reportPath}");
return failed == 0 ? 0 : 1;

internal sealed record TestResult(string Name, string Outcome, long DurationMilliseconds, string? Error);

internal sealed record RunnerReport(
    string Result,
    string RuntimeIdentifier,
    string RuntimeVersion,
    IReadOnlyList<TestResult> Tests,
    DateTimeOffset CompletedUtc);
