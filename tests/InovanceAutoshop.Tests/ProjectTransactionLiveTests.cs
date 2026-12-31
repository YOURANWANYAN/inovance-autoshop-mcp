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

            // 0) Declaration guards: create_project never overwrites an existing project;
            //    build_project over an existing target requires confirm=true and writes nothing otherwise.
            var (_, outCreate) = RunCli("autoshop_create_project", new { projectPath = hcp, model = "H5U" }, txHome);
            using (var d = JsonDocument.Parse(outCreate))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("OUTPUT_EXISTS", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after create_project guard");

            var (_, outBuild) = RunCli("autoshop_build_project", new
            {
                projectPath = hcp,
                model = "H5U",
                pous = new object[] { new { name = "MAIN", language = "LD", kind = "MAIN", il = "LD M8000\nOUT Y0" } }
            }, txHome);
            using (var d = JsonDocument.Parse(outBuild))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("CONFIRM_REQUIRED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after build_project guard");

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
                JsonElement sem = d.RootElement.GetProperty("semanticChanges");
                Assert.True(sem.GetProperty("available").GetBoolean(), outPrep);
                Assert.Contains(sem.GetProperty("changes").EnumerateArray(),
                    c => c.GetProperty("changeType").GetString() == "added" && c.GetProperty("key").GetString() == "SBR_TX_E2E");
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
                JsonElement semApplied = d.RootElement.GetProperty("semanticChanges");
                Assert.True(semApplied.GetProperty("available").GetBoolean());
                Assert.Equal("plan", semApplied.GetProperty("source").GetString());
                Assert.Contains(semApplied.GetProperty("changes").EnumerateArray(),
                    c => c.GetProperty("key").GetString() == "SBR_TX_E2E");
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

    // Optional live coverage for prepare_edit/apply_edit compile=true (runs the real native compiler).
    // Set AUTOSHOP_P0B_E2E_PROJECT and AUTOSHOP_P0B_E2E_COMPILE=1. Slow: several native compiles.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_CompileVerification()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        string? flag = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_COMPILE");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)) || flag != "1")
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable project copy and AUTOSHOP_P0B_E2E_COMPILE=1 to run the compile verification live test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_cmp_" + Guid.NewGuid().ToString("N")[..8]);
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

            // A) compile failure on staged copy -> VERIFICATION_FAILED, no plan, source untouched.
            var (_, outBad) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                compile = true,
                operations = new object[]
                {
                    new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_BAD", pouKind = "SBR", code = "g_no_such_var_xyz := 1;" } }
                }
            }, txHome);
            using (var d = JsonDocument.Parse(outBad))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outBad);
                Assert.Equal("VERIFICATION_FAILED", d.RootElement.GetProperty("code").GetString());
                JsonElement ver = d.RootElement.GetProperty("verification");
                Assert.False(ver.GetProperty("passed").GetBoolean());
                Assert.Equal("readback+compile", ver.GetProperty("method").GetString());
                JsonElement comp = d.RootElement.GetProperty("compilation");
                Assert.False(comp.GetProperty("passed").GetBoolean());
                Assert.True(comp.GetProperty("errorCount").GetInt32() > 0);
            }
            Assert.False(Directory.Exists(Path.Combine(txHome, "plans")) &&
                         Directory.EnumerateFiles(Path.Combine(txHome, "plans"), "*.json").Any(),
                         "compile failure must not create a plan");
            AssertSameSnapshot(before, Snapshot(projDir), "after compile-failed prepare");

            // B) compile-safe plan -> prepare and apply both verify with the native compiler.
            var (_, outGood) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                compile = true,
                operations = new object[]
                {
                    new { tool = "upsert_variables", args = new { tableName = "MainVar", variables = new object[] { new { name = "g_tx_cmp", dataType = "INT", initValue = "0" } } } },
                    new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_CMP", pouKind = "SBR", code = "g_tx_cmp := 1;" } }
                }
            }, txHome);
            string planId, backupId;
            using (var d = JsonDocument.Parse(outGood))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outGood);
                Assert.True(d.RootElement.GetProperty("compile").GetBoolean());
                Assert.True(d.RootElement.GetProperty("compilation").GetProperty("passed").GetBoolean(), outGood);
                Assert.Equal("readback+compile", d.RootElement.GetProperty("verification").GetProperty("method").GetString());
                planId = d.RootElement.GetProperty("planId").GetString()!;
                backupId = d.RootElement.GetProperty("backupId").GetString()!;
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after compile-safe prepare");

            var (_, outApply) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outApply))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outApply);
                Assert.True(d.RootElement.GetProperty("applied").GetBoolean());
                JsonElement comp = d.RootElement.GetProperty("compilation");
                Assert.True(comp.GetProperty("passed").GetBoolean(), outApply);
                Assert.Equal(0, comp.GetProperty("errorCount").GetInt32());
                Assert.Equal("readback+compile", d.RootElement.GetProperty("verification").GetProperty("method").GetString());
                Assert.True(d.RootElement.GetProperty("semanticChanges").GetProperty("available").GetBoolean());
            }

            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcp, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRestore);
                Assert.True(d.RootElement.GetProperty("restored").GetBoolean());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after restore_backup (compile test)");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }
}
