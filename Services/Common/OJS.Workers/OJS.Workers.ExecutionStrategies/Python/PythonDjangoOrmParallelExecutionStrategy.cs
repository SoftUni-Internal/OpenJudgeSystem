#nullable disable
namespace OJS.Workers.ExecutionStrategies.Python;

using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OJS.Workers.Common;
using OJS.Workers.Common.Helpers;
using OJS.Workers.ExecutionStrategies.Models;
using OJS.Workers.Executors;

using static OJS.Workers.Common.Constants;

/// <summary>
/// Runs all Django ORM tests with a single parallel "manage.py test" call.
/// Results are not parsed from the console output: a custom Django test runner (written to the working directory)
/// records every test result and writes them to a JSON report, which is validated before any test is marked as passed.
/// A test passes only if every test case in its file reported a passing outcome; anything unexpected results in
/// <see cref="PythonCodeExecuteAgainstUnitTestsExecutionStrategy{TSettings}.FailingTestsNotCapturedMessage"/>.
/// </summary>
public class PythonDjangoOrmParallelExecutionStrategy<TSettings> : PythonDjangoOrmExecutionStrategy<TSettings>
    where TSettings : PythonDjangoOrmExecutionStrategySettings
{
    // Maximum parallel tests to run
    private const int MaxParallelTests = 10;

    private const string TestRunnerModuleName = "ojs_judge_test_runner";
    private const string TestRunnerClassName = "OjsJsonTestRunner";
    private const string ReportPathPlaceholder = "__OJS_REPORT_PATH__";
    private const string TracebackHeader = "Traceback (most recent call last):";

    private const string NoOutputMessage =
        "The tests did not complete and produced no output, check if your code exits the program. " +
        "If the problem persists, please contact an Administrator.";

    // Django test runner that records the outcome of every test and writes them to a JSON report.
    // Each result is mapped to the label (tests.test_N) of the test file it belongs to.
    // The report is written only after the whole suite has run, so a missing report means the run did not complete.
    private const string TestRunnerSource = """
        import json
        import os
        import unittest

        from django.test.runner import DiscoverRunner
        from django.test.utils import iter_test_cases

        REPORT_PATH = __OJS_REPORT_PATH__

        FAILED_IMPORT_PREFIX = 'unittest.loader._FailedTest.'

        def get_label(test_id, labels):
            for label in labels:
                if test_id.startswith(label + '.') or f'({label}.' in test_id:
                    return label
                if test_id == FAILED_IMPORT_PREFIX + label.rsplit('.', 1)[-1]:
                    return label
            return None

        class OjsTestResult(unittest.TextTestResult):
            def __init__(self, *args, **kwargs):
                super().__init__(*args, **kwargs)
                self.ojs_records = []

            def _record(self, test, outcome, err=None):
                self.ojs_records.append({
                    'test_id': test.id(),
                    'outcome': outcome,
                    'message': self._exc_info_to_string(err, test) if err else '',
                })

            def addSuccess(self, test):
                super().addSuccess(test)
                self._record(test, 'success')

            def addFailure(self, test, err):
                super().addFailure(test, err)
                self._record(test, 'failure', err)

            def addError(self, test, err):
                super().addError(test, err)
                self._record(test, 'error', err)

            def addSkip(self, test, reason):
                super().addSkip(test, reason)
                self._record(test, 'skip')

            def addExpectedFailure(self, test, err):
                super().addExpectedFailure(test, err)
                self._record(test, 'expected_failure')

            def addUnexpectedSuccess(self, test):
                super().addUnexpectedSuccess(test)
                self._record(test, 'unexpected_success')

            def addSubTest(self, test, subtest, err):
                super().addSubTest(test, subtest, err)
                if err is not None:
                    outcome = 'failure' if issubclass(err[0], test.failureException) else 'error'
                    self._record(test, outcome, err)

        class OjsJsonTestRunner(DiscoverRunner):
            def get_resultclass(self):
                return OjsTestResult

            def build_suite(self, test_labels=None, **kwargs):
                self.ojs_labels = list(test_labels or [])
                return super().build_suite(test_labels, **kwargs)

            def run_suite(self, suite, **kwargs):
                found = {label: [] for label in self.ojs_labels}
                unmapped = []
                for test in iter_test_cases(suite):
                    label = get_label(test.id(), self.ojs_labels)
                    (found[label] if label else unmapped).append(test.id())

                result = super().run_suite(suite, **kwargs)

                report = {
                    'labels': self.ojs_labels,
                    'found': found,
                    'unmapped': unmapped,
                    'results': [
                        dict(record, label=get_label(record['test_id'], self.ojs_labels))
                        for record in result.ojs_records
                    ],
                }

                temp_path = REPORT_PATH + '.tmp'
                with open(temp_path, 'w', encoding='utf-8') as report_file:
                    json.dump(report, report_file)
                os.replace(temp_path, REPORT_PATH)

                return result
        """;

    // Printed by Django before running the tests, e.g. "Found 12 test(s)."
    private static readonly Regex FoundTestsRegex = new(@"^Found (?<count>\d+) test\(s\)\.\r?$", RegexOptions.Multiline);

    private static readonly HashSet<string> PassingOutcomes = ["success", "skip", "expected_failure"];
    private static readonly HashSet<string> FailingOutcomes = ["failure", "error", "unexpected_success"];

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public PythonDjangoOrmParallelExecutionStrategy(
        IOjsSubmission submission,
        IProcessExecutorFactory processExecutorFactory,
        IExecutionStrategySettingsProvider settingsProvider,
        ILogger<BaseExecutionStrategy<TSettings>> logger)
        : base(submission, processExecutorFactory, settingsProvider, logger)
    {
    }

    protected override async Task<IExecutionResult<TestResult>> RunTests(
        string codeSavePath,
        IExecutor executor,
        IChecker checker,
        IExecutionContext<TestsInputModel> executionContext,
        IExecutionResult<TestResult> result)
    {
        var tests = executionContext.Input.Tests.ToList();
        this.SaveTests(tests);

        // Each test file is passed as a module label: <working dir>/tests/test_0.py -> tests.test_0
        var testLabels = this.TestPaths
            .Select(p => $"{Path.GetFileName(Path.GetDirectoryName(p))}.{Path.GetFileNameWithoutExtension(p)}")
            .ToList();

        var reportPath = FileHelpers.BuildPath(this.WorkingDirectory, $"ojs_test_report_{Guid.NewGuid():N}.json");
        FileHelpers.WriteAllText(
            FileHelpers.BuildPath(this.WorkingDirectory, $"{TestRunnerModuleName}.py"),
            TestRunnerSource.Replace(ReportPathPlaceholder, JsonSerializer.Serialize(reportPath)));

        // --noinput prevents Django from waiting for an answer if a leftover test database exists
        var processExecutionResult = await this.Execute(
            this.Settings.PythonExecutablePath,
            this.ExecutionArguments.Concat([
                $"manage.py test --noinput --testrunner={TestRunnerModuleName}.{TestRunnerClassName} " +
                $"--parallel={Math.Min(MaxParallelTests, Environment.ProcessorCount)} {string.Join(" ", testLabels)}"
            ]),
            executor,
            executionContext);

        var output = (processExecutionResult.ReceivedOutput ?? string.Empty)
                     + Environment.NewLine
                     + (processExecutionResult.ErrorOutput ?? string.Empty);

        this.FixReceivedOutput(processExecutionResult);

        // A process killed for exceeding the time limit is a time limit, even though the executor marks any run
        // with error output as a runtime error (and Django always writes to the error output).
        if (processExecutionResult.ProcessWasKilled)
        {
            processExecutionResult.Type = ProcessExecutionResultType.TimeLimit;
        }

        Dictionary<string, string> messagesByLabel;
        if (!File.Exists(reportPath))
        {
            // The run did not complete (crash, error before the tests ran, time or memory limit).
            // Show the process output instead of a test result.
            if (processExecutionResult.Type == ProcessExecutionResultType.Success)
            {
                processExecutionResult.Type = ProcessExecutionResultType.RunTimeError;
                processExecutionResult.ErrorOutput = string.IsNullOrWhiteSpace(output)
                    ? NoOutputMessage
                    : output.Trim();
            }

            messagesByLabel = testLabels.ToDictionary(l => l, _ => FailingTestsNotCapturedMessage);
        }
        else
        {
            messagesByLabel = GetMessagesByLabel(ReadReport(reportPath), testLabels, GetFoundTestsCount(output));
        }

        for (var i = 0; i < tests.Count; i++)
        {
            result.Results.Add(CheckAndGetTestResult(tests[i], processExecutionResult, checker, messagesByLabel[testLabels[i]]));
        }

        return result;
    }

    /// <summary>
    /// Returns the N from Django's "Found N test(s)." line, or null if the line is missing or appears more than once.
    /// </summary>
    private static int? GetFoundTestsCount(string output)
    {
        var matches = FoundTestsRegex.Matches(output);

        return matches.Count == 1 && int.TryParse(matches[0].Groups["count"].Value, out var count)
            ? count
            : null;
    }

    private static TestReport ReadReport(string reportPath)
    {
        try
        {
            return JsonSerializer.Deserialize<TestReport>(File.ReadAllText(reportPath), ReportJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns a message for every label: <see cref="TestPassedMessage"/>, the failure details,
    /// or <see cref="PythonCodeExecuteAgainstUnitTestsExecutionStrategy{TSettings}.FailingTestsNotCapturedMessage"/>
    /// if the report cannot be trusted.
    /// </summary>
    private static Dictionary<string, string> GetMessagesByLabel(
        TestReport report,
        IReadOnlyList<string> testLabels,
        int? foundTestsCountInOutput)
    {
        var messages = testLabels.ToDictionary(l => l, _ => FailingTestsNotCapturedMessage);

        // The report must describe exactly the test files that were passed to Django, every test and result
        // must belong to one of them, and the number of tests it collected must match Django's "Found N test(s)."
        // line in the process output. Otherwise no result can be trusted.
        var reportIsValid =
            report is { Labels: not null, Found: not null, Unmapped: not null, Results: not null } &&
            report.Labels.SequenceEqual(testLabels) &&
            report.Found.Count == testLabels.Count &&
            testLabels.All(l => report.Found.TryGetValue(l, out var ids) && ids != null) &&
            report.Unmapped.Count == 0 &&
            report.Results.All(r => r is { TestId: not null, Outcome: not null } && r.Label != null && messages.ContainsKey(r.Label)) &&
            foundTestsCountInOutput == report.Found.Values.Sum(ids => ids.Count);

        if (!reportIsValid)
        {
            return messages;
        }

        foreach (var label in testLabels)
        {
            messages[label] = GetMessage(report.Found[label], report.Results.Where(r => r.Label == label).ToList());
        }

        return messages;
    }

    private static string GetMessage(IReadOnlyCollection<string> foundTestIds, IReadOnlyCollection<TestRecord> records)
    {
        // An outcome the strategy does not know about
        if (records.Any(r => !PassingOutcomes.Contains(r.Outcome) && !FailingOutcomes.Contains(r.Outcome)))
        {
            return FailingTestsNotCapturedMessage;
        }

        // A reported failure is always shown, even if other tests in the file have no result
        // (e.g. an error in setUpClass stops the remaining tests of the class from running)
        var failures = records.Where(r => FailingOutcomes.Contains(r.Outcome)).ToList();
        if (failures.Count > 0)
        {
            return string.Join(Environment.NewLine, failures.Select(GetFailureMessage));
        }

        // Pass only if the file contained tests, every found test has a passing result,
        // and every result belongs to a found test
        var passedTestIds = records.Select(r => r.TestId).ToHashSet();
        var allTestsPassed =
            foundTestIds.Count > 0 &&
            passedTestIds.SetEquals(foundTestIds);

        return allTestsPassed ? TestPassedMessage : FailingTestsNotCapturedMessage;
    }

    /// <summary>
    /// Returns the exception part of a failure's traceback, e.g. "AssertionError: '-rating' not found in ['rating']",
    /// like <see cref="PythonCodeExecuteAgainstUnitTestsExecutionStrategy{TSettings}.FailedTestsRegex"/> does for the
    /// non-parallel strategy. The exception starts at the first non-indented line after the last
    /// "Traceback (most recent call last):" line (frames and code lines are indented) and may span several lines,
    /// e.g. the diff of an assertEqual. Falls back to the whole message if no traceback is found.
    /// </summary>
    private static string GetFailureMessage(TestRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Message))
        {
            return $"{record.Outcome}: {record.TestId}";
        }

        var lines = record.Message.Replace("\r\n", "\n").Split('\n');
        var tracebackIndex = Array.FindLastIndex(lines, l => l.StartsWith(TracebackHeader, StringComparison.Ordinal));
        if (tracebackIndex < 0)
        {
            return record.Message.Trim();
        }

        var exceptionIndex = Array.FindIndex(
            lines,
            tracebackIndex + 1,
            l => l.Length > 0 && !char.IsWhiteSpace(l[0]));

        return exceptionIndex < 0
            ? record.Message.Trim()
            : string.Join(Environment.NewLine, lines[exceptionIndex..]).Trim();
    }

    private class TestReport
    {
        public List<string> Labels { get; set; }

        public Dictionary<string, List<string>> Found { get; set; }

        public List<string> Unmapped { get; set; }

        public List<TestRecord> Results { get; set; }
    }

    private class TestRecord
    {
        public string Label { get; set; }

        public string TestId { get; set; }

        public string Outcome { get; set; }

        public string Message { get; set; }
    }
}
