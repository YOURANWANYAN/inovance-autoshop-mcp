using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class GuiCaptureTests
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

    [Theory]
    [InlineData(null, "top")]
    [InlineData("", "top")]
    [InlineData("top", "top")]
    [InlineData("TOP", "top")]
    [InlineData("bottom", "bottom")]
    [InlineData("end", "bottom")]
    [InlineData("none", "none")]
    [InlineData("page", "page:1")]
    [InlineData("page:0", "page:0")]
    [InlineData("page:12", "page:12")]
    [InlineData("PAGE:200", "page:200")]
    public void NormalizeCaptureScroll_AcceptsExpectedForms(string? raw, string expected)
    {
        Assert.Equal(expected, AutoshopEngine.NormalizeCaptureScroll(raw));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("page:-1")]
    [InlineData("page:201")]
    [InlineData("page:abc")]
    [InlineData("top:1")]
    public void NormalizeCaptureScroll_RejectsInvalidValues(string raw)
    {
        Assert.Throws<ArgumentException>(() => AutoshopEngine.NormalizeCaptureScroll(raw));
    }

    [Fact]
    public void EncodePngFromBgraBottomUp_ProducesRgbPngWithTopDownRows()
    {
        // 2x2 BGRA, bottom-up rows. Each pixel little-endian: B,G,R,A.
        // bottom row: BGR(1,2,3) BGR(4,5,6); top row: BGR(7,8,9) BGR(10,11,12) -> RGB: (3,2,1)(6,5,4) / (9,8,7)(12,11,10)
        byte[] bgra =
        [
            1, 2, 3, 255,   4, 5, 6, 255,
            7, 8, 9, 255,  10, 11, 12, 255
        ];
        byte[] png = AutoshopEngine.EncodePngFromBgraBottomUp(bgra, 2, 2);

        Assert.True(png.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        int w = 0, h = 0, depth = 0, color = 0;
        byte[]? idat = null;
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            int data = pos + 8;
            if (type == "IHDR")
            {
                w = (png[data] << 24) | (png[data + 1] << 16) | (png[data + 2] << 8) | png[data + 3];
                h = (png[data + 4] << 24) | (png[data + 5] << 16) | (png[data + 6] << 8) | png[data + 7];
                depth = png[data + 8];
                color = png[data + 9];
            }
            else if (type == "IDAT")
            {
                idat = png[data..(data + len)];
            }
            pos += 12 + len;
        }
        Assert.Equal(2, w);
        Assert.Equal(2, h);
        Assert.Equal(8, depth);
        Assert.Equal(2, color); // RGB
        Assert.NotNull(idat);

        byte[] raw;
        using (var ms = new MemoryStream(idat!))
        using (var z = new ZLibStream(ms, CompressionMode.Decompress))
        using (var o = new MemoryStream())
        {
            z.CopyTo(o);
            raw = o.ToArray();
        }
        // Each row: filter byte 0 + 2 px * 3 bytes. PNG row 0 = top row (source row 1).
        Assert.Equal(new byte[] { 0, 9, 8, 7, 12, 11, 10, 0, 3, 2, 1, 6, 5, 4 }, raw);
    }

    [Fact]
    public void DefaultCapturePngPath_SanitizesProjectAndPouNames()
    {
        string p = AutoshopEngine.DefaultCapturePngPath("A/B:C*", "SBR_060_自动D");
        Assert.EndsWith(".png", p);
        string name = Path.GetFileName(p);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain('*', name);
        Assert.Contains("SBR_060_", name);
        Assert.Contains("A_B_C", name);
    }

    [Fact]
    public void ToolCatalog_ExposesCaptureLadderAndVisualVerifyOptions()
    {
        var cap = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_capture_ladder");
        Assert.NotNull(cap);
        Assert.Equal("capture_ladder", cap!.Action);
        var props = cap.InputSchema["properties"]!.AsObject();
        Assert.True(props.ContainsKey("projectPath"));
        Assert.True(props.ContainsKey("pouName"));
        Assert.True(props.ContainsKey("scroll"));
        Assert.True(props.ContainsKey("outputPng"));

        var conv = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_convert_ladder_inplace");
        Assert.NotNull(conv);
        var cprops = conv!.InputSchema["properties"]!.AsObject();
        Assert.True(cprops.ContainsKey("visualVerify"));
        Assert.True(cprops.ContainsKey("visualScroll"));
    }

    private static string BuildRepoMcpExe()
    {
        return McpExePath;
    }

    [SkippableFact]
    public void CaptureLadder_OptionalLiveProject_ProducesPng()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_CAPTURE_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_CAPTURE_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run the live hidden-desktop capture test. Optional AUTOSHOP_CAPTURE_E2E_POU selects the POU (default MAIN).");
        string exe = BuildRepoMcpExe();
        Assert.True(File.Exists(exe), $"Build solution first so '{exe}' exists.");

        string? pou = Environment.GetEnvironmentVariable("AUTOSHOP_CAPTURE_E2E_POU");
        if (string.IsNullOrWhiteSpace(pou)) pou = "MAIN";

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_capture_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "proj");
        string png = Path.Combine(tmpRoot, "capture.png");
        try
        {
            CopyDir(srcDir, projDir);
            string argFile = Path.Combine(tmpRoot, "args.json");
            Directory.CreateDirectory(tmpRoot);
            File.WriteAllText(argFile, JsonSerializer.Serialize(new
            {
                projectPath = projDir,
                pouName = pou,
                scroll = "top",
                outputPng = png,
                timeoutSeconds = 40
            }), new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("cli");
            psi.ArgumentList.Add("autoshop_capture_ladder");
            psi.ArgumentList.Add("@" + argFile);
            psi.Environment["AUTOSHOP_TX_HOME"] = Path.Combine(tmpRoot, "txhome");
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP CLI.");
            string stdout = p.StandardOutput.ReadToEnd();
            _ = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(180_000), "capture_ladder CLI timed out.");

            using JsonDocument doc = JsonDocument.Parse(stdout);
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean(), stdout);
            Assert.Equal(pou, root.GetProperty("openedPou").GetString(), ignoreCase: true);
            Assert.True(root.GetProperty("width").GetInt32() >= 800, stdout);
            Assert.True(root.GetProperty("height").GetInt32() >= 480, stdout);
            Assert.True(File.Exists(png), "PNG was not written: " + png);
            byte[] bytes = File.ReadAllBytes(png);
            Assert.True(bytes.Length > 5_000, $"PNG suspiciously small ({bytes.Length} bytes).");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src, "*", SearchOption.TopDirectoryOnly))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.EnumerateDirectories(src, "*", SearchOption.TopDirectoryOnly))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
