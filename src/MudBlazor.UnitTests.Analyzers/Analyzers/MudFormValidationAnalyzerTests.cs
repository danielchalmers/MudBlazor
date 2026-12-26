// Copyright (c) MudBlazor 2021
// MudBlazor licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using MudBlazor.Analyzers.TestComponents;
using MudBlazor.UnitTests.Analyzers.Internal;
using NUnit.Framework;

namespace MudBlazor.UnitTests.Analyzers;

extern alias MudBlazorAnalyzer;
using ValidationAnalyzer = MudBlazorAnalyzer::MudBlazor.Analyzers.MudFormValidationAnalyzer;

#nullable enable
[TestFixture]
public class MudFormValidationAnalyzerTests
{
    private const string FixtureClassName = "MudBlazor.Analyzers.TestComponents.FormValidation";

    private static AnalyzerOptions Options { get; set; } = null!;
    private static Compilation Compilation { get; set; } = null!;
    private static IReadOnlyList<Diagnostic> AllDiagnostics { get; set; } = null!;
    private static IReadOnlyList<Diagnostic> FixtureDiagnostics { get; set; } = null!;

    [OneTimeSetUp]
    public static async Task OneTimeSetup()
    {
        using var projectCompilation = await ProjectCompilation.CreateAsync(Util.ProjectPath());
        Compilation = projectCompilation.Compilation;

        var analyzer = new ValidationAnalyzer();
        Options = TestAnalyzerOptions.Create(
            MudBlazorAnalyzer::MudBlazor.Analyzers.AllowedAttributePattern.LowerCase,
            projectCompilation.AdditionalTexts);

        var diagnostics = await projectCompilation.GetDiagnosticsAsync(
            ImmutableArray.Create<DiagnosticAnalyzer>(analyzer),
            Options);

        diagnostics.Should().NotContain(d => d.Id == "AD0001");

        AllDiagnostics =
        [
            .. diagnostics.Where(d =>
                d.Id == ValidationAnalyzer.DiagnosticId)
        ];

        FixtureDiagnostics =
        [
            .. AllDiagnostics.Where(d =>
                d.Properties.TryGetValue(ValidationAnalyzer.ClassNamePropertyKey, out var name)
                && string.Equals(name, FixtureClassName, StringComparison.Ordinal))
        ];
    }

    [TestCase(1076, 5, "MudDatePicker", "DateTime?", "new Func<DateTime, string?>(EndDateValidation)")]
    [TestCase(4789, 12, "MudTimePicker", "TimeSpan?", "new Func<TimeSpan, string?>(MaxTimeCheck)")]
    [TestCase(9807, 16, "MudForm", "string?", "_validate")]
    public void WarnsOnceOnTheIncompatibleValidator(int issue, int line, string component, string fieldType, string expression)
    {
        var diagnostics = RegressionDiagnostics().Where(d => d.Location.GetMappedLineSpan().StartLinePosition.Line + 1 == line);
        var diagnostic = diagnostics.Should().ContainSingle($"issue #{issue} should identify the invalid delegate once").Which;
        diagnostic.Properties[ValidationAnalyzer.ComponentNamePropertyKey].Should().Be(component);
        diagnostic.Properties[ValidationAnalyzer.ExpectedValueTypePropertyKey].Should().Be(fieldType);
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).Should().Be(expression);
        diagnostic.GetMessage().Should().Contain($"'{fieldType}'");
        if (issue == 9807)
        {
            diagnostic.Properties[ValidationAnalyzer.ReasonKindPropertyKey].Should().Be(ValidationAnalyzer.ModelAsFieldReasonKind);
            diagnostic.Properties[ValidationAnalyzer.ActualValidatorTypePropertyKey].Should().Be("Func<MyViewModel, Task<bool>>");
            diagnostic.GetMessage().Should().Contain("MyViewModel").And.Contain("field");
        }
    }

    [Test]
    public void NestedFormDoesNotContributeFieldsToTheEnclosingForm()
    {
        var diagnostic = RegressionDiagnostics().Single(d => d.Location.GetMappedLineSpan().StartLinePosition.Line + 1 == 34);
        diagnostic.Properties[ValidationAnalyzer.ReasonKindPropertyKey].Should().Be(ValidationAnalyzer.ModelAsFieldReasonKind);
        diagnostic.Properties[ValidationAnalyzer.ActualValidatorTypePropertyKey].Should().Be("Func<MyViewModel, bool>");
    }

    [Test]
    public void IgnoresCorrectedValidatorsAndFormsWithUncertainOrCompatibleFields()
    {
        RegressionDiagnostics().Select(d => d.Location.GetMappedLineSpan().StartLinePosition.Line + 1)
            .Order().Should().Equal(5, 12, 16, 34);
    }

    private static IEnumerable<Diagnostic> RegressionDiagnostics() =>
        AllDiagnostics.Where(d => Path.GetFileName(d.Location.GetMappedLineSpan().Path) == "FormValidationRegressions.razor");

    /// <summary>
    /// Verifies that MUD0005 reports unsupported Validation types and missing For parameters while ignoring valid delegates, custom ValidateValue overrides, and pragma-suppressed usages.
    /// </summary>
    [Test]
    public void ReportsInvalidValidationConfigurationsAndIgnoresValidUsages()
    {
        var unsupported = ValidationAnalyzer.UnsupportedTypeReasonKind;
        var missingFor = ValidationAnalyzer.MissingForReasonKind;

        var expected = new (int Line, string Component, string ReasonKind)[]
        {
            (5, "MudNumericField", unsupported),
            (7, "MudTextField", unsupported),
            (9, "MudTextField", unsupported),
            (11, "MudTextField", unsupported),
            (13, "MudTextField", unsupported),
            (15, "MudTextField", unsupported),
            (17, "MudTextField", missingFor),
            (19, "MudDatePicker", unsupported),
            (21, "MudForm", unsupported),
            (23, "MudForm", unsupported),
            (55, "MudNumericField", unsupported)
        };

        var actual = FixtureDiagnostics
            .Select(d =>
            {
                var lineSpan = d.Location.GetMappedLineSpan();
                Path.GetFileName(lineSpan.Path).Should().Be("FormValidation.razor");
                d.Location.IsInSource.Should().BeTrue();
                return (
                    Line: lineSpan.StartLinePosition.Line + 1,
                    Component: d.Properties[ValidationAnalyzer.ComponentNamePropertyKey]!,
                    ReasonKind: d.Properties[ValidationAnalyzer.ReasonKindPropertyKey]!);
            })
            .OrderBy(x => x.Line)
            .ToList();

        actual.Should().Equal(expected);

        // Non-generic MudDatePicker should not be formatted as MudDatePicker<DateTime?>.
        var datePickerDiagnostic = FixtureDiagnostics.Single(d => d.Location.GetMappedLineSpan().StartLinePosition.Line + 1 == 19);
        datePickerDiagnostic.GetMessage().Should().Contain("'MudDatePicker' validates 'DateTime?' values");
        datePickerDiagnostic.GetMessage().Should().NotContain("MudDatePicker<");
        datePickerDiagnostic.Properties[ValidationAnalyzer.ExpectedValueTypePropertyKey].Should().Be("DateTime?");

        // Missing-For diagnostic should mention both For and Model.
        var missingForDiagnostic = FixtureDiagnostics.Single(d => d.Location.GetMappedLineSpan().StartLinePosition.Line + 1 == 17);
        missingForDiagnostic.GetMessage().Should().Contain("'For'");
        missingForDiagnostic.GetMessage().Should().Contain("'Model'");
    }

    [Test]
    public async Task ReportsSuppressedValidatorsOnlyInsidePragmas()
    {
        var options = new CompilationWithAnalyzersOptions(Options, onAnalyzerException: null,
            concurrentAnalysis: true, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: true);
        var diagnostics = await Compilation.WithAnalyzers([new ValidationAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync(CancellationToken.None);

        var suppressed = diagnostics.Where(d => d.Id == ValidationAnalyzer.DiagnosticId && d.IsSuppressed).ToList();
        suppressed.Select(d => d.Location.GetMappedLineSpan())
            .Select(span => (Path.GetFileName(span.Path), span.StartLinePosition.Line + 1))
            .Should().BeEquivalentTo([("FormValidation.razor", 45), ("FormValidationRegressions.razor", 102)]);
    }

    [Test]
    public async Task SupportsGlobalConfigSuppression()
    {
        using var projectCompilation = await ProjectCompilation.CreateAsync(Util.ProjectPath());
        var project = projectCompilation.Project;
        var config = SourceText.From("is_global = true\n\ndotnet_diagnostic.MUD0005.severity = none\n");
        var configured = project.AddAnalyzerConfigDocument(".globalconfig", config,
            filePath: Path.Combine(Path.GetDirectoryName(project.FilePath!)!, ".globalconfig")).Project;
        var compilation = await configured.GetCompilationAsync();
        var diagnostics = await compilation!.WithAnalyzers([new ValidationAnalyzer()], configured.AnalyzerOptions)
            .GetAnalyzerDiagnosticsAsync(CancellationToken.None);
        diagnostics.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that MUD0005 respects compilation-level diagnostic suppression.
    /// </summary>
    [Test]
    public void SupportsCompilationLevelSuppression()
    {
        var suppressedOptions = Compilation.Options.WithSpecificDiagnosticOptions(
            Compilation.Options.SpecificDiagnosticOptions.SetItem(
                ValidationAnalyzer.DiagnosticId,
                ReportDiagnostic.Suppress));

        var effective = CompilationWithAnalyzers.GetEffectiveDiagnostics(AllDiagnostics, Compilation.WithOptions(suppressedOptions));
        effective.Should().BeEmpty();
    }
}
#nullable restore
