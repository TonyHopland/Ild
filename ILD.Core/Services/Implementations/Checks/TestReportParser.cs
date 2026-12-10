using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>Reads the per-test results out of the report a check writes: JUnit XML (vitest and most others) or TRX (<c>dotnet test --report-xunit-trx</c> under Microsoft.Testing.Platform, or <c>--logger trx</c> under VSTest).</summary>
public static class TestReportParser
{
    private static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>The tests of one report, in the order the report lists them.</summary>
    /// <exception cref="FormatException">The report is not XML of the given format.</exception>
    public static List<CheckTestResult> Parse(string format, Stream report)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(report, settings);
            var document = XDocument.Load(reader);
            return format.ToLowerInvariant() switch
            {
                "junit" => ParseJUnit(document),
                "trx" => ParseTrx(document),
                _ => throw new FormatException($"Unknown report format '{format}'."),
            };
        }
        catch (XmlException ex)
        {
            throw new FormatException($"The report is not valid XML: {ex.Message}", ex);
        }
    }

    private static List<CheckTestResult> ParseJUnit(XDocument document)
    {
        if (document.Root is not { Name.LocalName: "testsuites" or "testsuite" } root)
            throw new FormatException("The report is not JUnit XML: its root is not testsuites or testsuite.");

        var results = new List<CheckTestResult>();
        foreach (var test in root.Descendants("testcase"))
        {
            var className = (string?)test.Attribute("classname");
            var name = (string?)test.Attribute("name") ?? string.Empty;
            var failure = test.Elements().FirstOrDefault(e => e.Name.LocalName is "failure" or "error");
            var outcome = failure is not null ? CheckTestOutcome.Failed
                : test.Elements("skipped").Any() ? CheckTestOutcome.Skipped
                : CheckTestOutcome.Passed;
            results.Add(new CheckTestResult
            {
                Name = Trim(string.IsNullOrEmpty(className) ? name : $"{className}.{name}", CheckTestResult.MaxNameLength),
                Outcome = outcome,
                DurationMs = SecondsToMs((string?)test.Attribute("time")),
                Message = failure is null ? null : TrimMessage((string?)failure.Attribute("message"), failure.Value),
            });
        }
        return results;
    }

    private static List<CheckTestResult> ParseTrx(XDocument document)
    {
        if (document.Root is not { Name.LocalName: "TestRun" })
            throw new FormatException("The report is not TRX: its root is not TestRun.");

        var results = new List<CheckTestResult>();
        foreach (var test in document.Descendants(Trx + "UnitTestResult"))
        {
            var outcome = ((string?)test.Attribute("outcome")) switch
            {
                "Passed" or "PassedButRunAborted" => CheckTestOutcome.Passed,
                "Failed" or "Error" or "Timeout" or "Aborted" => CheckTestOutcome.Failed,
                _ => CheckTestOutcome.Skipped,
            };
            var error = test.Element(Trx + "Output")?.Element(Trx + "ErrorInfo");
            results.Add(new CheckTestResult
            {
                Name = Trim((string?)test.Attribute("testName") ?? string.Empty, CheckTestResult.MaxNameLength),
                Outcome = outcome,
                DurationMs = TimeSpan.TryParse((string?)test.Attribute("duration"), CultureInfo.InvariantCulture, out var duration)
                    ? (long)Math.Round(duration.TotalMilliseconds)
                    : 0,
                Message = outcome == CheckTestOutcome.Failed
                    ? TrimMessage((string?)error?.Element(Trx + "Message"), (string?)error?.Element(Trx + "StackTrace"))
                    : null,
            });
        }
        return results;
    }

    private static long SecondsToMs(string? seconds)
        => double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0
            ? (long)Math.Round(value * 1000)
            : 0;

    private static string? TrimMessage(string? message, string? detail)
    {
        var parts = new[] { message?.Trim(), detail?.Trim() }
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct()
            .ToList();
        return parts.Count == 0 ? null : Trim(string.Join("\n", parts), CheckTestResult.MaxMessageLength);
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
