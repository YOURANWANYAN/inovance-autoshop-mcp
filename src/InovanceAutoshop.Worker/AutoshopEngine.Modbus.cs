using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using InovanceAutoshop.Worker.Modbus;

namespace InovanceAutoshop.Worker;

partial class AutoshopEngine
{
    private object HandleReadModbusMappings(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        int? connection = GetOptionalInt(args, "connection");
        List<string> locals = GetOptionalStringList(args, "locals");

        var pipeline = RunModbusPipeline(projectPath, connection, locals, minCycleMs: null);
        return new
        {
            ok = true,
            status = "modbus_tcp_read",
            read_only = true,
            pipeline.Baseline,
            connections = pipeline.Connections,
            findings = pipeline.Findings,
            warnings = pipeline.Warnings
        };
    }

    private object HandleReviewModbusMappings(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string outputPath = RequireStr(args, "outputPath");
        bool overwrite = GetBool(args, "overwrite", defaultValue: false);
        int? minCycleMs = GetOptionalInt(args, "minCycleMs");
        int? connection = GetOptionalInt(args, "connection");
        List<string> locals = GetOptionalStringList(args, "locals");

        if (minCycleMs.HasValue && minCycleMs.Value < 1)
        {
            throw new ToolErrorException(ModbusErrorCodes.InvalidArgument,
                "E_MODBUS_INVALID_ARGUMENT: minCycleMs must be a positive integer.");
        }

        string sourceRoot = ResolveSourceRoot(projectPath);
        ModbusOutputCheck outputCheck = ModbusReportWriter.ValidateOutputPath(outputPath, sourceRoot, overwrite);
        if (!outputCheck.Ok)
        {
            throw new ToolErrorException(outputCheck.Code, outputCheck.Error ?? outputCheck.Code);
        }

        var pipeline = RunModbusPipeline(projectPath, connection, locals, minCycleMs);

        var (outputSha256, dataRows) = ModbusReportWriter.WriteReviewCsv(
            outputCheck.FullPath, pipeline.Baseline, pipeline.Connections);
        string reviewSha256 = ModbusReportWriter.ComputeReviewSha256(pipeline.Baseline, pipeline.Connections);

        return new
        {
            ok = true,
            status = "modbus_tcp_review",
            read_only = true,
            pipeline.Baseline,
            connections = pipeline.Connections,
            findings = pipeline.Findings,
            findingCounts = pipeline.Findings.GroupBy(f => f.Code)
                .ToDictionary(g => g.Key, g => g.Count()),
            outputPath = outputCheck.FullPath,
            outputSha256,
            dataRows,
            reviewSha256,
            warnings = pipeline.Warnings
        };
    }

    private sealed record ModbusPipeline(
        ModbusBaseline Baseline,
        IReadOnlyList<ModbusConnectionSnapshot> Connections,
        IReadOnlyList<ModbusFinding> Findings,
        List<string> Warnings);

    private ModbusPipeline RunModbusPipeline(
        string projectPath,
        int? connectionFilter,
        List<string> locals,
        int? minCycleMs)
    {
        var warnings = new List<string>();
        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);

        string? cfgRelative = LocateConfigRelative(ws, warnings);
        string cfgPath = cfgRelative != null
            ? Path.Combine(ws.ProjectDir, cfgRelative)
            : Path.Combine(ws.ProjectDir, ModbusTcpConfigReader.FileName);

        if (!File.Exists(cfgPath))
        {
            throw new ToolErrorException(ModbusErrorCodes.ConfigMissing,
                $"E_MODBUS_CONFIG_MISSING: TcpModbusConfig.cfg not found in project '{ws.ProjectName}'.");
        }

        byte[] raw = File.ReadAllBytes(cfgPath);
        string configSha256 = ModbusTcpConfigReader.Sha256Hex(raw);
        string hcpSha256 = File.Exists(ws.HcpPath) ? ModbusTcpConfigReader.Sha256HexFile(ws.HcpPath) : "";

        IReadOnlyList<ModbusConnectionSnapshot> parsed;
        try
        {
            parsed = ModbusTcpConfigReader.Parse(raw);
        }
        catch (ModbusFormatException ex)
        {
            string detail = $"E_{ex.Code}: {ex.Message}" +
                (ex.Offset.HasValue ? $" (offset {ex.Offset}, field '{ex.Field}')" : "") +
                (ex.Connection.HasValue ? $" (connection {ex.Connection})" : "") +
                (ex.Row.HasValue ? $" (row {ex.Row})" : "");
            throw new ToolErrorException(ex.Code, detail);
        }

        var resolved = ModbusMappingValidator.ResolveDirectOperands(parsed);
        var findings = ModbusMappingValidator.Validate(resolved, minCycleMs);

        IEnumerable<ModbusConnectionSnapshot> visible = resolved;
        if (connectionFilter.HasValue)
        {
            visible = visible.Where(c => c.Ordinal == connectionFilter.Value);
        }
        if (locals.Count > 0)
        {
            var keys = locals.Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0).ToList();
            visible = visible.Select(c =>
            {
                var kept = c.Mappings.Where(m => keys.Any(k => m.LocalStart.ToLowerInvariant().Contains(k))).ToList();
                return c with { Mappings = kept };
            }).Where(c => connectionFilter.HasValue || c.Mappings.Count > 0);
        }

        var baseline = new ModbusBaseline(
            Project: ws.ProjectName,
            ConfigPath: cfgPath,
            HcpSha256: hcpSha256,
            ConfigSha256: configSha256,
            SymbolTableHashes: new Dictionary<string, string>());

        return new ModbusPipeline(baseline, visible.ToList(), findings, warnings);
    }

    private static string? LocateConfigRelative(ProjectWorkspaceContext ws, List<string> warnings)
    {
        try
        {
            XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
            var record = HcpProjectXml.GetFileRecords(doc)
                .FirstOrDefault(r => string.Equals(r.FileName, ModbusTcpConfigReader.FileName, StringComparison.OrdinalIgnoreCase));
            return record?.FileName;
        }
        catch
        {
            warnings.Add("HCP project XML could not be read; locating TcpModbusConfig.cfg by directory fallback.");
            return null;
        }
    }

    private static string ResolveSourceRoot(string projectPath)
    {
        string full = Path.GetFullPath(projectPath.Trim());
        return File.Exists(full) ? Path.GetDirectoryName(full) ?? full : full;
    }

    private static int? GetOptionalInt(JsonElement args, string prop)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(prop, out JsonElement p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int n)) return n;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out int s)) return s;
        return null;
    }

    private static List<string> GetOptionalStringList(JsonElement args, string prop)
    {
        var result = new List<string>();
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(prop, out JsonElement p)) return result;
        if (p.ValueKind != JsonValueKind.Array) return result;
        foreach (JsonElement item in p.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                result.Add(item.GetString()!.Trim());
            }
        }
        return result;
    }
}
