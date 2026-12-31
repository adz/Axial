using Xunit;

namespace Axial.Build.Tests;

public sealed class ReleasePolicyTests
{
    [Fact]
    public void Release_reviews_tag_policy_before_packaging()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, ".github/workflows/release.yml")))
            root = root.Parent;
        Assert.NotNull(root);
        var whole = File.ReadAllText(Path.Combine(root!.FullName, ".github/workflows/release.yml"));
        var start = whole.IndexOf("\n  packages:\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "The packages have a job of their own.");
        var workflow = whole[start..whole.IndexOf("\n  documents:\n", start, StringComparison.Ordinal)];
        var checkout = workflow.IndexOf("ref: ${{ needs.version.outputs.tag }}", StringComparison.Ordinal);
        var build = workflow.IndexOf("dotnet build src/Axial.Tool/Axial.Tool.fsproj", StringComparison.Ordinal);
        var check = workflow.IndexOf("check --full --configuration Release", StringComparison.Ordinal);
        var pack = workflow.IndexOf("- name: Pack libraries", StringComparison.Ordinal);
        Assert.True(checkout >= 0 && checkout < build, "Build the tool from the resolved release tag, including resumed releases.");
        Assert.True(build < check && check < pack, "Full guardrails and policy review must succeed before packaging or publication.");
        var tests = workflow.IndexOf("dotnet test Axial.slnx", StringComparison.Ordinal);
        var upload = workflow.IndexOf("- name: Upload the packages", StringComparison.Ordinal);
        Assert.True(check < tests && tests < pack && pack < upload, "Every test must succeed before the packages leave the job.");
        var publish = whole[whole.IndexOf("\n  publish-nuget:\n", StringComparison.Ordinal)..];
        Assert.Contains("    needs: packages\n", publish[..publish.IndexOf("steps:", StringComparison.Ordinal)]);
        var reviewStep = workflow[workflow.LastIndexOf("      - name:", check, StringComparison.Ordinal)..workflow.IndexOf("      - name:", check, StringComparison.Ordinal)];
        Assert.DoesNotContain("continue-on-error", reviewStep);
        Assert.DoesNotContain("|| true", reviewStep);
        Assert.Contains("dotnet --roll-forward Major artifacts/bin/Axial.Tool/release/Axial.Tool.dll check --full --configuration Release", reviewStep);
    }
}
