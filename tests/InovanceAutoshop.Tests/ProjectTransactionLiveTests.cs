using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

// Optional live end-to-end coverage for the P0-B transaction layer.
// Set AUTOSHOP_P0B_E2E_PROJECT to a DISPOSABLE COPY of an AutoShop project
// (.hcp file or project directory). The test copies it again into %TEMP% and
// runs every write against that copy only; the env project is never modified.
public class ProjectTransactionLiveTests
{
    private static string RepoRoot
    {
        get
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "InovanceAutoshopMcp.sln"))) return dir;
                dir = Path.GetDirectoryName(dir) ?? "";
            }
            throw new DirectoryNotFoundException("Could not locate InovanceAutoshopMcp.sln ancestor.");
        }
    }

    private static string McpExePath
    {
        get
        {
            string rel = Path.Combine(RepoRoot, "src", "InovanceAutoshop.McpServer", "bin", "Release", "net8.0", "inovance-autoshop-mcp.exe");
            if (File.Exists(rel)) return rel;
            string dbg = Path.Combine(RepoRoot, "src", "InovanceAutoshop.McpServer", "bin", "Debug", "net8.0", "inovance-autoshop-mcp.exe");
            return File.Exists(dbg) ? dbg : rel;
        }
    }

    private static (int ExitCode, string Stdout) RunCli(string tool, object argsObj, string txHome)
    {
        string argFile = Path.Combine(Path.GetTempPath(), "mcp_tx_arg_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(argFile, JsonSerializer.Serialize(argsObj), new UTF8Encoding(false));
            var psi = new ProcessStartInfo
            {
                FileName = McpExePath,
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("cli");
            psi.ArgumentList.Add(tool);
            psi.ArgumentList.Add("@" + argFile);
            psi.Environment["AUTOSHOP_TX_HOME"] = txHome;
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start inovance-autoshop-mcp.exe");
            string stdout = p.StandardOutput.ReadToEnd();
            _ = p.StandardError.ReadToEnd();
            p.WaitForExit(240_000);
            return (p.ExitCode, stdout);
        }
        finally
        {
            try { if (File.Exists(argFile)) File.Delete(argFile); } catch { }
        }
    }

    private static Dictionary<string, string> Snapshot(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            map[rel] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
        }
        return map;
    }

    private static void AssertSameSnapshot(Dictionary<string, string> a, Dictionary<string, string> b, string context)
    {
        Assert.True(a.Count == b.Count, $"{context}: file count {a.Count} != {b.Count}");
        foreach (var kv in a)
        {
            Assert.True(b.TryGetValue(kv.Key, out string? h), $"{context}: missing file {kv.Key}");
            Assert.Equal(kv.Value, h);
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, file);
            string target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_DryRunConfirmPrepareApplyAndRestore()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run the transaction layer live test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "proj");
        try
        {
            CopyDir(srcDir, projDir);
            string hcpName = Path.GetFileName(envProject!);
            if (Directory.Exists(envProject!))
                hcpName = Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).First()!;
            string hcp = Path.Combine(projDir, hcpName);
            var before = Snapshot(projDir);

            // 1) dryRun: tool reports the predicted change set, source stays byte-identical.
            var (rcDry, outDry) = RunCli("autoshop_upsert_st_pou", new { projectPath = hcp, pouName = "SBR_TX_D0", pouKind = "SBR", code = "g_tx := 1;", dryRun = true }, txHome);
            Assert.True(rcDry == 0, $"dryRun failed: {outDry}");
            using (var d = JsonDocument.Parse(outDry))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outDry);
                JsonElement tx = d.RootElement.GetProperty("transaction");
                Assert.True(tx.GetProperty("dryRun").GetBoolean());
                Assert.False(tx.GetProperty("applied").GetBoolean());
                Assert.True(tx.GetProperty("rollbackAvailable").GetBoolean() == false);
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after dryRun");

            // 2) destructive tool without confirm -> CONFIRM_REQUIRED, source untouched.
            var (_, outConfirm) = RunCli("autoshop_delete_pou", new { projectPath = hcp, pouName = "SBR_TX_D0" }, txHome);
            using (var d = JsonDocument.Parse(outConfirm))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("CONFIRM_REQUIRED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after CONFIRM_REQUIRED");

            // 3) prepare_edit (plan only) + apply_edit + restore_backup round-trip.
            var (_, outPrep) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                operations = new object[] { new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_E2E", pouKind = "SBR", code = "g_tx := 2;" } } }
            }, txHome);
            string planId, backupId, baseFp;
            using (var d = JsonDocument.Parse(outPrep))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outPrep);
                planId = d.RootElement.GetProperty("planId").GetString()!;
                backupId = d.RootElement.GetProperty("backupId").GetString()!;
                baseFp = d.RootElement.GetProperty("baselineFingerprint").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(planId));
                Assert.True(File.Exists(Path.Combine(txHome, "plans", planId + ".json")));
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after prepare_edit");

            var (_, outApply) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outApply))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outApply);
                Assert.True(d.RootElement.GetProperty("applied").GetBoolean());
                Assert.Equal(baseFp, d.RootElement.GetProperty("beforeSha256").GetString());
                JsonElement changed = d.RootElement.GetProperty("changedFiles");
                Assert.Contains(changed.EnumerateArray(), e => e.GetString() == "SBR_TX_E2E.ST");
                Assert.Equal(0, d.RootElement.GetProperty("unexpectedChanges").GetArrayLength());
                Assert.True(d.RootElement.GetProperty("verification").GetProperty("passed").GetBoolean());
            }
            Assert.True(File.Exists(Path.Combine(projDir, "SBR_TX_E2E.ST")));

            var (_, outAgain) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outAgain))
            {
                Assert.Equal("PLAN_ALREADY_APPLIED", d.RootElement.GetProperty("code").GetString());
            }

            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcp, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRestore);
                Assert.True(d.RootElement.GetProperty("restored").GetBoolean());
                Assert.True(d.RootElement.GetProperty("verifiedRestored").GetBoolean());
                Assert.Equal(baseFp, d.RootElement.GetProperty("afterSha256").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after restore_backup");
            Assert.False(File.Exists(Path.Combine(projDir, "SBR_TX_E2E.ST")));
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }
}
