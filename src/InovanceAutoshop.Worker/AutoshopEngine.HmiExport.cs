using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static InovanceAutoshop.Worker.NativeInterop;

namespace InovanceAutoshop.Worker;

// Headless, read-only export of a variable folder from an H530 (.gvt) project into
// AutoShop's native "导出为HMI变量" EasyMonitor CSV format.
//
// Format reference: AutoShop V4.12 "导出为HMI变量" native export (structure validated, anonymized comparison only):
//   - GBK (no BOM), CRLF, 13 comma-separated columns, header block + one blank line + column row.
//   - Every variable leaf (array elements and struct members expanded recursively) is one row.
//   - Address column is "<UB|UW> <7-digit uppercase hex>" where the numeric value is the variable's
//     PLC bit address as assigned by IH530SysResMgr::AllocUDVarAddr (same value GetVarAddrByName
//     returns and VarNameAndAddr.csv lists as 0X...). Bool leaves use "UB"; every other leaf uses "UW".
//   - Array element stride is the native element bit length (GetDataTypeBitLen of the element type):
//     BOOL 1 bit, INT 16 bits, DINT/REAL 32 bits, struct bit length for struct arrays.
//   - Struct layout (validated against the reference export): BOOL scalar members are packed at the
//     current bit offset; every non-BOOL member (and every array) starts on a 16-bit boundary.
//   - Element comments for top-level primitive arrays come from the variable's init-value text
//     ("value\x07comment" entries; "N()" denotes N empty entries); struct member leaves use the
//     member's own comment from the struct definition (raw, including AutoShop control markers).
//     Plain scalar variables use the variable comment.
//   - Connection is empty (internal connection); 采集周期=100ms, 采集模式=1, 变量组Id=1, and
//     上限/下限/初始值 are empty for every row, matching the native export.
public sealed unsafe partial class AutoshopEngine
{
    private sealed record HmiStructMember(string Name, string Type, string Comment);
    private sealed class HmiStructDef
    {
        public string Name = "";
        public int BitLen;
        public bool FromXmlFallback;
        public List<HmiStructMember> Members = new();
    }

    private sealed class HmiExportState
    {
        public required string ProjectDir;
        public required string AutoShopDir;
        public required ProjectWorkspaceContext Workspace;
        public Dictionary<string, HmiStructDef?> StructCache = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> BitLenCache = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, uint>? AddrMapFallback;
        public Dictionary<string, XElement>? SysDataTypeMap;
        public bool SysDataTypeLoaded;
        public List<string> Warnings = new();
        public IntPtr FnLoadStru;
        public IntPtr FnGetAddrByName;
        public IntPtr FnGetTypeBitLen;
        public HashSet<string> WarnedOnce = new(StringComparer.OrdinalIgnoreCase);
        // Address provenance / validation bookkeeping
        public HashSet<string> CsvVarNames = new(StringComparer.OrdinalIgnoreCase);
        public bool CsvLoaded;
        public string LastAddrSource = "none";
        public HashSet<string> NativeOnlyVars = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Table, string Name, uint Addr, int Bits)> AllocRanges = new();
        public List<(string Code, string Message)> FatalIssues = new();
    }

    private object HandleExportHmiVariables(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string outputPath = RequireStr(args, "outputPath");
        bool overwrite = GetBool(args, "overwrite", defaultValue: false);
        string addressSync = (GetStr(args, "addressSync") ?? "auto").Trim().ToLowerInvariant();
        if (addressSync is not ("auto" or "always" or "never"))
            throw new ArgumentException($"Invalid 'addressSync' value '{addressSync}'. Allowed: auto (default), always, never.");
        string? folderName = GetStr(args, "folderName");
        var requestedTables = new List<string>();
        if (args.TryGetProperty("tables", out JsonElement tablesEl))
        {
            if (tablesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tablesEl.EnumerateArray())
                {
                    string? s = t.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) requestedTables.Add(s.Trim());
                }
            }
            else if (tablesEl.ValueKind == JsonValueKind.String)
            {
                foreach (string s in (tablesEl.GetString() ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!string.IsNullOrWhiteSpace(s)) requestedTables.Add(s.Trim());
                }
            }
        }

        if (string.IsNullOrWhiteSpace(folderName) && requestedTables.Count == 0)
            throw new ArgumentException("Either 'folderName' or 'tables' must be provided.");
        if (!string.IsNullOrWhiteSpace(folderName) && requestedTables.Count > 0)
        {
            // folderName takes precedence per tool contract; keep behaviour explicit instead of silently mixing.
            requestedTables.Clear();
        }

        bool allowInsideProject = GetBool(args, "allowInsideProject", defaultValue: false);
        string projectFull = Path.GetFullPath(projectPath.Trim());
        string sourceDir = Directory.Exists(projectFull) ? projectFull : Path.GetDirectoryName(projectFull) ?? "";
        // Output path policy (task book §3.4): outside the project by default -> OUTPUT_INSIDE_SOURCE;
        // inside only with allowInsideProject=true and an allowed artifact glob; existing project files are
        // never overwritten -> SOURCE_FILE_OVERWRITE_FORBIDDEN; existing artifact/target needs overwrite=true -> OUTPUT_EXISTS.
        HmiOutputCheck outputCheck = HmiOutputPolicy.Check(outputPath, sourceDir, overwrite, allowInsideProject);
        if (!outputCheck.Ok)
        {
            return new
            {
                ok = false,
                code = outputCheck.Code,
                error = outputCheck.Error,
                outputPath = outputCheck.FullPath
            };
        }
        string fullOutput = outputCheck.FullPath;
        bool overwritesExisting = outputCheck.OverwritesExisting;

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);
        // Native project init/address allocation can rewrite table files with identical content (touching mtimes).
        // When ResolveReadOnly resolved the live project directory, isolate a private temp copy so the source stays untouched.
        string? tempRoot = null;
        string originalCwd = Directory.GetCurrentDirectory();
        ProjectWorkspaceContext workWs = ws;
        if (ws.SnapshotPath == null)
            workWs = CloneWorkspaceToTemp(ws, out tempRoot);

        try
        {
        XDocument doc = HcpProjectXml.LoadHcp(workWs.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);
        if (!isH530)
            throw new NotSupportedException("export_hmi_variables supports H530 (H5U/Easy/H6U) projects with .gvt variable folders; H123U (H3U/H2U/H1U) symbol tables are not supported.");

        // Resolve target tables from folder.txt (VAR section) or explicit tables argument.
        var folderMap = HmiVariableExportRules.ParseFolderTxtVarFoldersFile(workWs.ProjectDir, out bool folderTxtFound);
        var tablesUsed = new List<string>();
        string resolvedFolder = folderName?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(folderName))
        {
            if (!folderMap.TryGetValue(resolvedFolder, out List<string>? folderTables) || folderTables.Count == 0)
            {
                string available = string.Join(", ", folderMap.Keys.OrderBy(k => k, StringComparer.Ordinal));
                throw new InvalidOperationException(
                    $"Folder '{resolvedFolder}' was not found in folder.txt VAR section (or contains no .gvt tables).{(folderTxtFound ? "" : " folder.txt was not found next to the project.")} Available folders: [{available}]");
            }
            tablesUsed.AddRange(folderTables);
        }
        else
        {
            foreach (string t in requestedTables)
            {
                string tn = t.EndsWith(".gvt", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
                if (!File.Exists(Path.Combine(workWs.ProjectDir, tn + ".gvt")))
                    throw new InvalidOperationException($"Variable table '{tn}' was not found in the project directory ('{Path.Combine(workWs.ProjectDir, tn + ".gvt")}').");
                tablesUsed.Add(tn);
            }
        }
        tablesUsed = tablesUsed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // ---- address sync: compile in the private clone only when the project content changed ----
        // A headless session keeps saved addresses only after a successful compile; without it newly added
        // variables can receive unallocated first-fit addresses. The compile is cached by a content
        // fingerprint of the clone (hcp + folder.txt + *.gvt + *.stru) in %LOCALAPPDATA%, never in the project.
        string fingerprint = ComputeHmiFingerprint(workWs.ProjectDir, Path.GetFileName(workWs.HcpPath));
        string cacheFile = HmiAddressCacheFile(projectFull);
        HmiCompileCacheEntry? cached = ReadHmiCompileCache(cacheFile);
        bool cacheFresh = cached != null && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal);
        bool compileSkipped = true;
        string? skipReason = null;
        long compileMs = 0;
        if (addressSync == "never")
        {
            skipReason = "addressSync=never";
        }
        else if (addressSync == "auto" && cacheFresh)
        {
            if (!cached!.Ok)
            {
                return new
                {
                    ok = false,
                    code = "COMPILE_FAILED",
                    error = $"COMPILE_FAILED: the last headless compile of this exact project content failed ({cached.ErrorCount} error(s) at {cached.CompiledUtc:O}); export aborted because addresses cannot be trusted. {cached.Summary}",
                    projectPath = Path.GetFullPath(projectPath),
                    folderName,
                    tablesUsed,
                    compile = new { ok = false, errorCount = cached.ErrorCount, elapsedMs = cached.ElapsedMs, summary = cached.Summary, cached = true },
                    addressSync = new { mode = addressSync, executed = false, skipped = true, skipReason = "cached-compile-failure", fingerprint, compileOk = false, elapsedMs = 0L, cacheFile }
                };
            }
            skipReason = "fingerprint-unchanged";
        }
        else
        {
            compileSkipped = false;
        }

        if (!compileSkipped)
        {
            object compileRaw = RunNativeCompileCore(workWs);
            var cnode = JsonSerializer.SerializeToNode(compileRaw, Program.WireJson) as System.Text.Json.Nodes.JsonObject;
            bool cok = cnode?["ok"]?.GetValue<bool>() ?? false;
            int cErr = cnode?["errorCount"]?.GetValue<int>() ?? -1;
            long cMs = cnode?["elapsedMs"]?.GetValue<long>() ?? 0;
            string cSummary = cnode?["summary"]?.GetValue<string>() ?? (cok ? "Compile succeeded." : "Compile failed.");
            compileMs = cMs;
            WriteHmiCompileCache(cacheFile, new HmiCompileCacheEntry(fingerprint, cok, cErr, cSummary, DateTime.UtcNow, cMs));
            if (!cok)
            {
                var diags = new List<string>();
                if (cnode?["diagnostics"] is System.Text.Json.Nodes.JsonArray arr)
                {
                    foreach (var d in arr.Take(8))
                        diags.Add(d?.ToString() ?? "");
                }
                return new
                {
                    ok = false,
                    code = "COMPILE_FAILED",
                    error = $"COMPILE_FAILED: headless compile of the temporary project copy failed ({cErr} error(s)); export aborted because addresses cannot be trusted. {cSummary}",
                    projectPath = Path.GetFullPath(projectPath),
                    folderName,
                    tablesUsed,
                    compile = new { ok = cok, errorCount = cErr, elapsedMs = cMs, summary = cSummary, diagnostics = diags },
                    addressSync = new { mode = addressSync, executed = true, skipped = false, skipReason = (string?)null, fingerprint, compileOk = false, elapsedMs = cMs }
                };
            }
        }
        object addressSyncInfo = new
        {
            mode = addressSync,
            executed = !compileSkipped,
            skipped = compileSkipped,
            skipReason,
            fingerprint,
            compileOk = true,
            elapsedMs = compileMs,
            cacheFile
        };

        using var session = OpenProjectSession(workWs, doc, isH530: true);

        var state = new HmiExportState
        {
            ProjectDir = workWs.ProjectDir,
            AutoShopDir = AutoShopDir,
            Workspace = workWs,
            FnLoadStru = (IntPtr)_fnLoadStru,
            FnGetAddrByName = GetProcAddress(_hIm, "?GetVarAddrByName@IH530SysResMgr@@SAHAAKV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z"),
            FnGetTypeBitLen = GetProcAddress(_hIm, "?GetDataTypeBitLen@IH530SysResMgr@@SAIV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z")
        };
        if (state.FnGetAddrByName == IntPtr.Zero)
            state.Warnings.Add("Native GetVarAddrByName export not found; falling back to VarNameAndAddr.csv for addresses.");
        if (state.FnGetTypeBitLen == IntPtr.Zero)
            state.Warnings.Add("Native GetDataTypeBitLen export not found; using built-in primitive sizes only.");
        state.Warnings.Add(
            "FIXED_DEFAULTS: the EasyMonitor header GUID is generated per export; 变量组Id=\"1\", 采集周期=\"100ms\", 采集模式=\"1\", 数组计数=\"1\" and empty 连接/上限/下限/初始值 are fixed constants of this exporter, not values derived from the project.");

        var rows = new List<HmiCsvRow>();
        var tableStats = new List<object>();
        foreach (string table in tablesUsed)
        {
            int before = rows.Count;
            ExpandHmiVarTable(state, table, rows);
            tableStats.Add(new { tableName = table, rowCount = rows.Count - before });
        }

        // ---- post-expansion validation: refuse to emit rows whose addresses cannot be trusted ----
        ValidateHmiState(state);
        if (state.FatalIssues.Count > 0)
        {
            return new
            {
                ok = false,
                code = state.FatalIssues[0].Code,
                error = $"{state.FatalIssues[0].Code}: {state.FatalIssues[0].Message}",
                projectPath = Path.GetFullPath(projectPath),
                folderName,
                tablesUsed,
                issues = state.FatalIssues.Take(20).Select(f => new { code = f.Code, message = f.Message }).ToList(),
                warnings = state.Warnings,
                addressSync = addressSyncInfo
            };
        }

        // Build CSV text (GBK, CRLF).
        string csvText = HmiVariableExportRules.BuildCsvText(rows, DateTime.Now, Guid.NewGuid());
        byte[] bytes;
        Encoding gbk = Encoding.GetEncoding(936);
        try
        {
            Encoding strictGbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            bytes = strictGbk.GetBytes(csvText);
        }
        catch (EncoderFallbackException)
        {
            bytes = gbk.GetBytes(csvText);
            state.Warnings.Add("Some characters were not representable in GBK and were replaced with '?'.");
        }

        // Overwriting an existing target is only allowed after backing it up; record before/after hashes.
        string? targetBackupPath = null;
        string? sha256Before = null;
        if (overwritesExisting && File.Exists(fullOutput))
        {
            byte[] previousBytes = File.ReadAllBytes(fullOutput);
            sha256Before = Convert.ToHexString(SHA256.HashData(previousBytes)).ToLowerInvariant();
            targetBackupPath = BackupArtifactTarget(fullOutput, previousBytes);
            if (targetBackupPath == null)
            {
                return new
                {
                    ok = false,
                    code = "OVERWRITE_BACKUP_FAILED",
                    error = $"OVERWRITE_BACKUP_FAILED: could not back up the existing target '{fullOutput}' before overwriting it; nothing was written.",
                    outputPath = fullOutput
                };
            }
        }

        // Atomic write: temp file in the same directory, then move over target.
        string? parent = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string tmp = fullOutput + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, fullOutput, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }

        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new
        {
            ok = true,
            projectPath = Path.GetFullPath(projectPath),
            folderName = folderName,
            tablesUsed,
            tableCount = tablesUsed.Count,
            tableRowCounts = tableStats,
            rowCount = rows.Count,
            outputPath = fullOutput,
            sha256,
            byteLength = bytes.Length,
            format = "easymonitor_csv",
            encoding = "GBK",
            overwritten = overwritesExisting,
            targetBackupPath,
            sha256Before,
            allowInsideProject,
            snapshotPath = ws.SnapshotPath,
            snapshotUtc = ws.SnapshotUtc,
            warning = ws.SnapshotWarning,
            addressSync = addressSyncInfo,
            warnings = state.Warnings
        };
        }
        finally
        {
            try { Directory.SetCurrentDirectory(originalCwd); } catch { }
            if (tempRoot != null)
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }
    }

    private static ProjectWorkspaceContext CloneWorkspaceToTemp(ProjectWorkspaceContext src, out string tempRoot)
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "inovance-hmi-export-" + Guid.NewGuid().ToString("N"));
        string dst = Path.Combine(tempRoot, "project");
        string srcDir = Path.GetFullPath(src.ProjectDir);
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string target = Path.Combine(dst, rel);
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
        return new ProjectWorkspaceContext
        {
            HcpPath = Path.Combine(dst, Path.GetFileName(src.HcpPath)),
            ProjectDir = dst,
            ProjectName = src.ProjectName,
            SnapshotPath = null,
            SnapshotUtc = null,
            AutoPackHcpp = false
        };
    }

    private void ExpandHmiVarTable(HmiExportState st, string tableName, List<HmiCsvRow> rows)
    {
        IntPtr pGvt = _fnLoadVarTbl(MakeByValCStringW(tableName));
        if (pGvt == IntPtr.Zero)
        {
            st.Warnings.Add($"Variable table '{tableName}' could not be loaded; skipped.");
            return;
        }
        IntPtr pInfo = pGvt + 0x34;
        int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
        for (int i = 0; i < cnt; i++)
        {
            IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
            if (pVi == IntPtr.Zero) continue;
            string name = RawVarInfoStr(pVi, 1);
            string typeStr = RawVarInfoStr(pVi, 19);
            string comment = RawVarInfoStr(pVi, 3);
            string initVal = RawVarInfoStr(pVi, 5);
            if (string.IsNullOrEmpty(name)) continue;
            ExpandHmiVariable(st, tableName, name, typeStr, comment, initVal, rows);
        }
    }

    private void ExpandHmiVariable(HmiExportState st, string table, string name, string typeStr, string varComment, string initVal, List<HmiCsvRow> rows)
    {
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(typeStr);
        if (!spec.Valid)
        {
            WarnOnce(st, $"UNSUPPORTED_TYPE:{typeStr}", $"Unsupported or multi-dimensional type '{typeStr}' on {table}.{name}; skipped.");
            return;
        }

        uint baseAddr = GetVariableBitAddress(st, name);
        if (baseAddr == uint.MaxValue)
        {
            WarnOnce(st, "ADDR_MISSING:" + name, $"Bit address for {table}.{name} could not be resolved; skipped.");
            return;
        }

        if (HmiVariableExportRules.IsEasyMonitorPrimitive(spec.BaseType))
        {
            int elemBits = GetScalarBitLen(st, spec.BaseType);
            var mapped = HmiVariableExportRules.MapPrimitiveToEasyMonitor(spec.BaseType, elemBits);
            if (mapped == null)
            {
                WarnOnce(st, $"UNSUPPORTED_TYPE:{typeStr}", $"Unsupported primitive type '{typeStr}' on {table}.{name}; skipped.");
                return;
            }
            if (!spec.IsArray)
            {
                rows.Add(HmiVariableExportRules.MakeRow(name, mapped.Value.EasyType, mapped.Value.Length, baseAddr, spec.BaseType, varComment));
                RecordAllocRange(st, table, name, baseAddr, elemBits);
                return;
            }
            List<string> elemComments = HmiVariableExportRules.ParseArrayInitComments(initVal);
            int total = spec.ArrayLen;
            RecordAllocRange(st, table, name, baseAddr, elemBits * total);
            for (int i = 0; i < total; i++)
            {
                string c = i < elemComments.Count ? elemComments[i] : "";
                string idx = HmiVariableExportRules.FormatArrayIndex(i, spec.Dimensions);
                rows.Add(HmiVariableExportRules.MakeRow(name + idx, mapped.Value.EasyType, mapped.Value.Length, baseAddr + (uint)(i * elemBits), spec.BaseType, c));
            }
            return;
        }

        // Struct (or array of struct)
        HmiStructDef? def = GetStructDef(st, spec.BaseType);
        if (def == null || def.Members.Count == 0)
        {
            WarnOnce(st, $"UNKNOWN_STRUCT:{spec.BaseType}", $"Struct type '{spec.BaseType}' on {table}.{name} could not be resolved; skipped.");
            return;
        }
        int structBits = GetScalarBitLen(st, spec.BaseType);
        if (structBits <= 0)
        {
            WarnOnce(st, $"UNKNOWN_STRUCT_SIZE:{spec.BaseType}", $"Struct type '{spec.BaseType}' on {table}.{name} has no resolvable size; skipped.");
            return;
        }
        int elements = spec.IsArray ? spec.ArrayLen : 1;
        RecordAllocRange(st, table, name, baseAddr, structBits * elements);
        for (int i = 0; i < elements; i++)
        {
            uint elemAddr = baseAddr + (uint)(i * structBits);
            string prefix = spec.IsArray ? name + HmiVariableExportRules.FormatArrayIndex(i, spec.Dimensions) : name;
            FlattenStruct(st, def, elemAddr, prefix, 0, rows);
        }
    }

    private void FlattenStruct(HmiExportState st, HmiStructDef def, uint baseAddr, string prefix, int depth, List<HmiCsvRow> rows)
    {
        if (depth > 16)
        {
            WarnOnce(st, "STRUCT_DEPTH:" + def.Name, $"Struct nesting too deep at '{prefix}' ({def.Name}); skipped.");
            return;
        }
        int offset = 0;
        foreach (HmiStructMember m in def.Members)
        {
            HmiTypeSpec ms = HmiVariableExportRules.ParseTypeSpec(m.Type);
            if (!ms.Valid)
            {
                // Size of a skipped member is unknown, so every following member offset would be wrong.
                st.FatalIssues.Add(("STRUCT_LAYOUT_UNKNOWN", $"Struct {def.Name} member '{m.Name}' has unsupported type '{m.Type}'; member offsets after it in '{prefix}' cannot be computed."));
                return;
            }
            bool scalarBool = !ms.IsArray && ms.BaseType.Equals("BOOL", StringComparison.OrdinalIgnoreCase);
            if (!scalarBool) offset = AlignUp(offset, 16);

            int memberBits = GetTypeBitLen(st, m.Type, ms);
            if (memberBits <= 0)
            {
                st.FatalIssues.Add(("STRUCT_LAYOUT_UNKNOWN", $"Struct {def.Name} member '{m.Name}' type '{m.Type}' has no resolvable size; member offsets after it in '{prefix}' cannot be computed."));
                return;
            }

            if (HmiVariableExportRules.IsEasyMonitorPrimitive(ms.BaseType))
            {
                int elemBits = GetScalarBitLen(st, ms.BaseType);
                var mapped = HmiVariableExportRules.MapPrimitiveToEasyMonitor(ms.BaseType, elemBits);
                if (mapped == null)
                {
                    WarnOnce(st, $"MEMBER_TYPE:{m.Type}", $"Unsupported member type '{m.Type}' ({def.Name}.{m.Name}); skipped.");
                    offset += memberBits;
                    continue;
                }
                int n = ms.IsArray ? ms.ArrayLen : 1;
                for (int k = 0; k < n; k++)
                {
                    uint addr = baseAddr + (uint)(offset + k * elemBits);
                    string nm = ms.IsArray ? $"{prefix}.{m.Name}{HmiVariableExportRules.FormatArrayIndex(k, ms.Dimensions)}" : $"{prefix}.{m.Name}";
                    rows.Add(HmiVariableExportRules.MakeRow(nm, mapped.Value.EasyType, mapped.Value.Length, addr, ms.BaseType, m.Comment));
                }
            }
            else
            {
                HmiStructDef? sub = GetStructDef(st, ms.BaseType);
                if (sub == null || sub.Members.Count == 0)
                {
                    WarnOnce(st, $"UNKNOWN_STRUCT:{ms.BaseType}", $"Struct type '{ms.BaseType}' ({def.Name}.{m.Name}) could not be resolved; skipped.");
                    offset += memberBits;
                    continue;
                }
                int n = ms.IsArray ? ms.ArrayLen : 1;
                int subElemBits = GetScalarBitLen(st, ms.BaseType);
                for (int k = 0; k < n; k++)
                {
                    uint addr = baseAddr + (uint)(offset + k * subElemBits);
                    string nm = ms.IsArray ? $"{prefix}.{m.Name}{HmiVariableExportRules.FormatArrayIndex(k, ms.Dimensions)}" : $"{prefix}.{m.Name}";
                    FlattenStruct(st, sub, addr, nm, depth + 1, rows);
                }
            }
            offset += memberBits;
        }
    }

    private static int AlignUp(int value, int align) => (value + align - 1) / align * align;

    private uint GetVariableBitAddress(HmiExportState st, string name)
    {
        if (st.AddrMapFallback == null)
        {
            st.AddrMapFallback = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string mapPath = Path.Combine(st.ProjectDir, "VarNameAndAddr.csv");
                if (File.Exists(mapPath))
                {
                    st.CsvLoaded = true;
                    string text = File.ReadAllText(mapPath, Encoding.Unicode);
                    foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                    {
                        if (line.Length == 0) continue;
                        string[] p = line.Split('\t');
                        if (p.Length >= 2 && p[1].StartsWith("0X", StringComparison.OrdinalIgnoreCase) &&
                            uint.TryParse(p[1].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint a))
                        {
                            st.AddrMapFallback[p[0]] = a;
                            st.CsvVarNames.Add(p[0]);
                        }
                    }
                }
            }
            catch { /* best-effort fallback */ }
        }
        st.LastAddrSource = "none";
        if (st.AddrMapFallback.TryGetValue(name, out uint mapped))
        {
            st.LastAddrSource = "csv";
            return mapped;
        }
        if (st.FnGetAddrByName != IntPtr.Zero)
        {
            uint addr = 0;
            int rc = ((delegate* unmanaged[Cdecl]<uint*, IntPtr, int>)st.FnGetAddrByName)(&addr, MakeByValCStringW(name));
            if (rc != 0)
            {
                st.LastAddrSource = "native";
                // A variable without an entry in the GUI address map was allocated inside this headless session
                // (first-fit over unregistered system-variable holes), so its address is not trustworthy.
                if (st.CsvLoaded && !st.CsvVarNames.Contains(name)) st.NativeOnlyVars.Add(name);
                return addr;
            }
        }
        return uint.MaxValue;
    }

    private int GetScalarBitLen(HmiExportState st, string baseType)
    {
        if (st.BitLenCache.TryGetValue(baseType, out int cached)) return cached;
        int len = 0;
        HmiStructDef? sdef = TryGetStructDefNoRecurse(st, baseType);
        if (sdef != null && sdef.FromXmlFallback && sdef.BitLen > 0)
        {
            len = sdef.BitLen;
        }
        else if (st.FnGetTypeBitLen != IntPtr.Zero)
        {
            len = (int)((delegate* unmanaged[Cdecl]<IntPtr, uint>)st.FnGetTypeBitLen)(MakeByValCStringW(baseType));
        }
        if (len <= 0)
        {
            string u = baseType.ToUpperInvariant();
            len = u switch
            {
                "BOOL" => 1,
                "INT" or "UINT" or "WORD" => 16,
                "DINT" or "UDINT" or "DWORD" or "REAL" => 32,
                "LREAL" => 64,
                _ => 0
            };
            Match sm = Regex.Match(u, @"^W?STRING<(\d+)>$");
            if (len == 0 && sm.Success)
                len = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture) * (u.StartsWith("W", StringComparison.Ordinal) ? 16 : 8);
        }
        st.BitLenCache[baseType] = len;
        return len;
    }

    private int GetTypeBitLen(HmiExportState st, string typeStr, HmiTypeSpec spec)
    {
        if (st.BitLenCache.TryGetValue(typeStr, out int cached)) return cached;
        int elemBits = GetScalarBitLen(st, spec.BaseType);
        if (elemBits <= 0) return 0;
        int len = !spec.IsArray ? elemBits : AlignUp(elemBits * spec.ArrayLen, 16);
        st.BitLenCache[typeStr] = len;
        return len;
    }

    private HmiStructDef? TryGetStructDefNoRecurse(HmiExportState st, string typeName)
    {
        if (st.StructCache.TryGetValue(typeName, out HmiStructDef? cached)) return cached;
        // Native struct lookup (project .stru + system structs registered by InitSysRes)
        if (st.FnLoadStru != IntPtr.Zero)
        {
            IntPtr pStru = ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)st.FnLoadStru)(MakeByValCStringW(typeName));
            if (pStru != IntPtr.Zero)
            {
                IntPtr pInfo = pStru + 0x34;
                int mc = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
                if (mc > 0)
                {
                    var def = new HmiStructDef { Name = typeName, FromXmlFallback = false };
                    for (int i = 0; i < mc; i++)
                    {
                        IntPtr pMi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
                        if (pMi == IntPtr.Zero) continue;
                        def.Members.Add(new HmiStructMember(RawVarInfoStr(pMi, 1), RawVarInfoStr(pMi, 19), RawVarInfoStr(pMi, 3)));
                    }
                    st.StructCache[typeName] = def;
                    return def;
                }
            }
        }
        // Fallback: AutoShop SysDataTypeDef.xml (system structs such as _sMC_CAM_NODE)
        XElement? el = FindSysDataTypeElement(st, typeName);
        if (el != null)
        {
            var def = new HmiStructDef { Name = typeName, FromXmlFallback = true };
            if (int.TryParse(el.Element("TypeBit")?.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tb))
                def.BitLen = tb;
            foreach (XElement mem in el.Element("Struct")?.Elements("Member") ?? Enumerable.Empty<XElement>())
            {
                string mn = mem.Element("Name")?.Value.Trim() ?? "";
                string mt = mem.Element("DataType")?.Value.Trim() ?? "";
                if (mn.Length == 0) continue;
                string mc = "";
                XElement? nameEl = mem.Element("Name");
                if (nameEl != null)
                {
                    for (XNode? prev = nameEl.PreviousNode; prev != null; prev = prev.PreviousNode)
                    {
                        if (prev is XComment cm) { mc = cm.Value.Trim(); break; }
                        if (prev is XText tx && !string.IsNullOrWhiteSpace(tx.Value)) break;
                    }
                }
                if (mc.Length == 0)
                {
                    XComment? beforeMember = mem.PreviousNode as XComment;
                    if (beforeMember == null)
                    {
                        for (XNode? prev = mem.PreviousNode; prev != null; prev = prev.PreviousNode)
                        {
                            if (prev is XComment cm2) { mc = cm2.Value.Trim(); break; }
                            if (prev is XText tx2 && !string.IsNullOrWhiteSpace(tx2.Value)) break;
                        }
                    }
                    else mc = beforeMember.Value.Trim();
                }
                def.Members.Add(new HmiStructMember(mn, mt, mc));
            }
            st.StructCache[typeName] = def;
            return def;
        }
        st.StructCache[typeName] = null;
        return null;
    }

    private HmiStructDef? GetStructDef(HmiExportState st, string typeName) => TryGetStructDefNoRecurse(st, typeName);

    private static XElement? FindSysDataTypeElement(HmiExportState st, string typeName)
    {
        if (!st.SysDataTypeLoaded)
        {
            st.SysDataTypeLoaded = true;
            try
            {
                string path = Path.Combine(st.AutoShopDir, "xml", "SysDataTypeDef.xml");
                if (File.Exists(path))
                {
                    XDocument xdoc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
                    st.SysDataTypeMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
                    if (xdoc.Root != null)
                    {
                        // SysDataTypeDef.xml: <DataTypeDef><StdDataType>..</StdDataType><SysDataType><_sXXX>..</_sXXX></SysDataType></DataTypeDef>
                        foreach (XElement e in xdoc.Root.Descendants())
                        {
                            if (e.Element("TypeCode") == null && e.Element("Struct") == null && e.Element("TypeBit") == null)
                                continue;
                            string key = e.Name.LocalName;
                            if (key is "Member" or "Struct") continue;
                            st.SysDataTypeMap[key] = e;
                        }
                    }
                }
            }
            catch { st.SysDataTypeMap = null; }
        }
        if (st.SysDataTypeMap == null) return null;
        return st.SysDataTypeMap.TryGetValue(typeName, out XElement? el) ? el : null;
    }

    private static string? BackupArtifactTarget(string fullOutput, byte[] previousBytes)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InovanceAutoshopMcp", "artifact-backups");
            Directory.CreateDirectory(dir);
            string name = Path.GetFileName(fullOutput) + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N")[..8];
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, previousBytes);
            return path;
        }
        catch { return null; }
    }

    private static void WarnOnce(HmiExportState st, string key, string message)
    {
        if (st.WarnedOnce.Add(key)) st.Warnings.Add(message);
    }

    // ---- address-sync helpers (fingerprint + compile cache + validation) ----

    private sealed record HmiCompileCacheEntry(string Fingerprint, bool Ok, int ErrorCount, string Summary, DateTime CompiledUtc, long ElapsedMs);

    private static void RecordAllocRange(HmiExportState st, string table, string name, uint baseAddr, long bits)
    {
        if (bits <= 0 || bits > int.MaxValue) return;
        st.AllocRanges.Add((table, name, baseAddr, (int)bits));
    }

    private static void ValidateHmiState(HmiExportState st)
    {
        // 1) Variables allocated only inside the headless session (absent from the GUI address map).
        if (st.NativeOnlyVars.Count > 0)
        {
            var names = st.NativeOnlyVars.OrderBy(n => n, StringComparer.Ordinal).Take(10).ToList();
            st.FatalIssues.Add(("ADDR_UNALLOCATED",
                $"{st.NativeOnlyVars.Count} variable(s) are missing from VarNameAndAddr.csv and were allocated inside the headless session (first-fit, can collide with system variables): {string.Join(", ", names)}. Open and compile/save the project in AutoShop so the address map contains them."));
        }
        else if (!st.CsvLoaded)
        {
            st.Warnings.Add("ADDR_MAP_MISSING: VarNameAndAddr.csv was not found in the project; every address comes from the headless session and cannot be cross-checked against the GUI map.");
        }

        // 2) Overlapping bit ranges among the exported base variables.
        if (st.AllocRanges.Count > 1)
        {
            var sorted = st.AllocRanges.OrderBy(r => r.Addr).ToList();
            for (int i = 1; i < sorted.Count && st.FatalIssues.Count < 20; i++)
            {
                var prev = sorted[i - 1];
                var cur = sorted[i];
                long prevEnd = (long)prev.Addr + prev.Bits;
                if (cur.Addr < prevEnd)
                {
                    st.FatalIssues.Add(("ADDR_CONFLICT",
                        $"Bit address overlap: {prev.Table}.{prev.Name} [0x{prev.Addr:X}..0x{prevEnd:X}) overlaps {cur.Table}.{cur.Name} [0x{cur.Addr:X}..0x{(long)cur.Addr + cur.Bits:X})."));
                }
            }
        }
    }

    // SHA256 over the clone's exported material: project .hcp/.hcpp, folder.txt, every *.gvt and every *.stru.
    // Content-based (not mtime) so copies/restores do not defeat the cache.
    private static string ComputeHmiFingerprint(string projectDir, string hcpFileName)
    {
        var files = new List<string>();
        if (!string.IsNullOrEmpty(hcpFileName))
        {
            string hcp = Path.Combine(projectDir, hcpFileName);
            if (File.Exists(hcp)) files.Add(hcp);
        }
        string folderTxt = Path.Combine(projectDir, "folder.txt");
        if (File.Exists(folderTxt)) files.Add(folderTxt);
        files.AddRange(Directory.EnumerateFiles(projectDir, "*.gvt", SearchOption.TopDirectoryOnly));
        files.AddRange(Directory.EnumerateFiles(projectDir, "*.stru", SearchOption.AllDirectories));
        var rels = files
            .Select(f => (Full: f, Rel: Path.GetRelativePath(projectDir, f).Replace('\\', '/')))
            .OrderBy(x => x.Rel, StringComparer.Ordinal)
            .ToList();
        using var ih = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lenBuf = stackalloc byte[8];
        foreach (var (full, rel) in rels)
        {
            ih.AppendData(Encoding.UTF8.GetBytes(rel));
            ih.AppendData(new byte[] { 0 });
            byte[] content = File.ReadAllBytes(full);
            BinaryPrimitives.WriteInt64LittleEndian(lenBuf, content.Length);
            ih.AppendData(lenBuf);
            ih.AppendData(content);
        }
        return Convert.ToHexString(ih.GetHashAndReset()).ToLowerInvariant();
    }

    private static string HmiAddressCacheFile(string projectDir)
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        byte[] keyBytes = SHA1.HashData(Encoding.UTF8.GetBytes(projectDir.TrimEnd('\\', '/').ToLowerInvariant()));
        string key = Convert.ToHexString(keyBytes).ToLowerInvariant();
        return Path.Combine(root, "InovanceAutoshopMcp", "hmi-addr-cache", key + ".json");
    }

    private static HmiCompileCacheEntry? ReadHmiCompileCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            JsonElement r = d.RootElement;
            string? fp = r.TryGetProperty("fingerprint", out JsonElement p1) ? p1.GetString() : null;
            if (string.IsNullOrEmpty(fp)) return null;
            bool ok = r.TryGetProperty("ok", out JsonElement p2) && p2.ValueKind == JsonValueKind.True;
            int ec = r.TryGetProperty("errorCount", out JsonElement p3) && p3.TryGetInt32(out int e) ? e : 0;
            string sum = r.TryGetProperty("summary", out JsonElement p4) ? p4.GetString() ?? "" : "";
            DateTime utc = r.TryGetProperty("compiledUtc", out JsonElement p5) && p5.TryGetDateTime(out DateTime dt) ? dt : DateTime.MinValue;
            long ms = r.TryGetProperty("elapsedMs", out JsonElement p6) && p6.TryGetInt64(out long m) ? m : 0;
            return new HmiCompileCacheEntry(fp!, ok, ec, sum, utc, ms);
        }
        catch { return null; }
    }

    private static void WriteHmiCompileCache(string path, HmiCompileCacheEntry e)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(new
            {
                fingerprint = e.Fingerprint,
                ok = e.Ok,
                errorCount = e.ErrorCount,
                summary = e.Summary,
                compiledUtc = e.CompiledUtc.ToString("O", CultureInfo.InvariantCulture),
                elapsedMs = e.ElapsedMs
            }, Program.WireJson);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* cache is best-effort; never fails the export */ }
    }

    private static string RawVarInfoStr(IntPtr pVi, int slot)
    {
        IntPtr cs = IntPtr.Zero;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*>)GetVSlot(pVi, slot))(pVi, &cs);
        string val = ReadCStringW((IntPtr)(&cs));
        CStringDtorW((IntPtr)(&cs));
        return val;
    }
}
