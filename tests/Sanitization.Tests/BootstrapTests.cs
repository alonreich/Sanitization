using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace Sanitization.Tests;

public sealed class BootstrapTests
{
    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "build", "RepoBuild", "Release.cs"))) return d.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    [Theory]
    [InlineData("{\"sdk\":{\"version\":\"11.0.101\",\"rollForward\":\"disable\"}}", "11.0.101")]
    [InlineData("{\"sdk\":{\"version\":\"9.0.300\",\"rollForward\":\"latestFeature\"}}", "")]
    [InlineData("{\"sdk\":{\"version\":\"9.0.300\"}}", "")]
    [InlineData(null, "")]
    public void Only_a_project_that_forbids_newer_versions_gets_exactly_its_sdk(string? pin, string expected)
    {
        var text = File.ReadAllText(Path.Combine(Root(), "build", "Bootstrap.ps1")).Replace("\r\n", "\n");
        var start = text.IndexOf("function Get-PinnedSdk {", StringComparison.Ordinal);
        var function = text[start..(text.IndexOf("\n}\n", start, StringComparison.Ordinal) + 3)];
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sanitization-bootstrap-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            if (pin is not null) File.WriteAllText(Path.Combine(folder, "global.json"), pin);
            var script = Path.Combine(folder, "pin.ps1");
            File.WriteAllText(script, "$repo = $PSScriptRoot\n" + function + "'[' + (Get-PinnedSdk) + ']'\n");
            var info = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }) info.ArgumentList.Add(a);
            using var run = Process.Start(info)!;
            Assert.Equal("[" + expected + "]", run.StandardOutput.ReadToEnd().Trim());
            run.WaitForExit();
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void The_sync_leaves_the_rules_and_tools_of_a_project_with_its_own_alone()
    {
        var sync = File.ReadAllText(Path.Combine(Root(), "developer_tools", "Sync-Projects.ps1"));
        Assert.Contains("\"sharedRules\"", sync);
        Assert.Contains("if (-not $ownRules) { $wrappers }", sync);
        Assert.Contains("if (-not $ownRules) { 'AGENTS.md', 'CLAUDE.md', 'GEMINI.md' }", sync);
    }

    [Fact]
    public void The_repair_command_in_the_messages_exists_and_is_copied_to_every_project()
    {
        var root = Root();
        foreach (var name in new[] { "LeakScan.cs", "TestGate.cs" })
            Assert.Contains("Folder-Access.ps1", File.ReadAllText(Path.Combine(root, "build", "RepoBuild", name)));
        Assert.True(File.Exists(Path.Combine(root, "build", "Folder-Access.ps1")));
        Assert.Contains(@"\build\Folder-Access.ps1", File.ReadAllText(Path.Combine(root, "developer_tools", "Sync-Projects.ps1")));
    }
}
