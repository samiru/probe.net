using System.Text.Json;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Xunit;

namespace Probe.Core.Tests;

public sealed class PlanValidatorTests
{
    [Fact]
    public void Validate_ValidPlan_SucceedsWithoutErrors()
    {
        var plan = new InstrumentationPlan
        {
            Version = 1,
            Session = "investigate-orders",
            Solution = "Orders.sln",
            Targets =
            [
                new TargetSelector
                {
                    Project = "Orders.Api",
                    Type = "Orders.Api.OrderService",
                    Method = "LoadAsync",
                    Probes = [ProbeKindNames.Method]
                }
            ]
        };

        var result = PlanValidator.Validate(plan);
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Validate_InvalidPlan_ReportsAllErrors()
    {
        var plan = new InstrumentationPlan
        {
            Version = 99,
            Session = "bad session name!",
            Solution = "",
            Targets =
            [
                new TargetSelector
                {
                    Lines = new LineRange { Start = 10, End = 5 },
                    Probes = ["unknown-probe"]
                }
            ],
            Options = new PlanOptions
            {
                BufferCapacity = 10,
                SampleRate = 2.0
            }
        };

        var result = PlanValidator.Validate(plan);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("version", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("session", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("solution", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("lines.end", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("unknown probe type", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("bufferCapacity", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("sampleRate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_AllImplementedProbeKinds_SucceedWithoutWarnings()
    {
        var plan = new InstrumentationPlan
        {
            Version = 1,
            Session = "s1",
            Solution = "App.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "App.Service",
                    Probes =
                    [
                        ProbeKindNames.Method, ProbeKindNames.Await, ProbeKindNames.Invocation,
                        ProbeKindNames.Block, ProbeKindNames.Statement, ProbeKindNames.Loop,
                        ProbeKindNames.Branch, ProbeKindNames.Counter, ProbeKindNames.Value
                    ]
                }
            ]
        };

        var result = PlanValidator.Validate(plan);
        Assert.True(result.IsValid);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void JsonRoundTrip_PreservesDefaultsAndPrivacyFlags()
    {
        var json = """
        {
          "version": 1,
          "session": "test-session",
          "solution": "Sample.sln",
          "targets": [
            { "project": "Sample.Api", "method": "Get*", "probes": ["method"] }
          ],
          "exclude": ["*.Tests", "*.Designer.cs"]
        }
        """;

        var plan = JsonSerializer.Deserialize<InstrumentationPlan>(json, ProbeJson.Pretty);
        Assert.NotNull(plan);
        Assert.False(plan!.Options.CaptureArguments);
        Assert.False(plan.Options.CaptureReturnValues);
        Assert.False(plan.Options.CaptureExceptionMessages);
        Assert.True(plan.Options.CaptureExceptions);
        Assert.Equal(2, plan.Exclude.Count);
    }

    [Theory]
    [InlineData("MyApp.Tests", "*.Tests", true)]
    [InlineData("Pages/Home.Designer.cs", "*.Designer.cs", true)]
    [InlineData("Services/OrderService.cs", "Services/*.cs", true)]
    [InlineData("Services/Sub/OrderService.cs", "Services/**/*.cs", true)]
    [InlineData("Services/OrderService.cs", "*.Tests", false)]
    public void GlobMatcher_MatchesExpectedPatterns(string input, string pattern, bool expected)
    {
        Assert.Equal(expected, GlobMatcher.IsAnyMatch(input, [pattern]));
    }

    [Fact]
    public void StalenessChecker_DetectsModifiedAndMissingFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "probe-core-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fileA = Path.Combine(tempDir, "A.cs");
            var fileB = Path.Combine(tempDir, "B.cs");
            File.WriteAllText(fileA, "class A {}");
            File.WriteAllText(fileB, "class B {}");

            var manifest = new ProbeManifest
            {
                SourceChecksums =
                [
                    new SourceFileChecksum { RelativePath = "A.cs", OriginalPath = fileA, Sha256 = ChecksumUtility.ComputeFileSha256(fileA) },
                    new SourceFileChecksum { RelativePath = "B.cs", OriginalPath = fileB, Sha256 = ChecksumUtility.ComputeFileSha256(fileB) }
                ]
            };

            Assert.Empty(StalenessChecker.Check(manifest));

            File.WriteAllText(fileA, "class A { void M() {} }");
            File.Delete(fileB);

            var stale = StalenessChecker.Check(manifest);
            Assert.Equal(2, stale.Count);
            Assert.Contains(stale, s => s.RelativePath == "A.cs" && !s.Missing);
            Assert.Contains(stale, s => s.RelativePath == "B.cs" && s.Missing);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
