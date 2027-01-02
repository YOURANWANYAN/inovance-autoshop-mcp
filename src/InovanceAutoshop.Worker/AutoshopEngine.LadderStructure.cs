using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using InovanceAutoshop.Worker.LadderStructure;

namespace InovanceAutoshop.Worker;

/// <summary>
/// LD-A: read-only ladder structure inspection. The long-lived parent only resolves the read-only
/// workspace, filters the HCP records, assembles the child request and maps the child result. The
/// native project session, IL decompile and ladder snapshot are built inside a one-shot isolated
/// child Worker (see <see cref="IsolatedLdStructureRunner"/>); the child exits so the OS reclaims
/// native memory and handles. Network numbers are NOT a native fact: only connector clusters and
/// y-overlap inference are reported, always uncertain.
/// </summary>
partial class AutoshopEngine
{
    private object HandleReadLadderStructure(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        List<string> requestedPouNames = GetOptionalStringList(args, "pouNames");
        bool includeRawElements = GetBool(args, "includeRawElements", false);

        // Managed parent work: read-only workspace resolution + HCP record filtering only.
        ProjectWorkspaceContext originalWs;
        try
        {
            originalWs = HcppContainer.ResolveReadOnly(projectPath);
        }
        catch (Exception ex)
        {
            return new
            {
                ok = false,
                status = "failed",
                read_only = true,
                errorCode = LadderStructureErrorCodes.FormatUnsupported,
                error = "工程快照/清单解析失败：" + ex.Message,
                pous = Array.Empty<LdPouResult>()
            };
        }

        // Code-level isolation: when ResolveReadOnly returned the live project directory (no lock),
        // clone a private temp copy before any native session opens it. The HcppContainer snapshot
        // path is reused as-is and must never be deleted here.
        string? tempRoot = null;
        ProjectWorkspaceContext workWs;
        string workspaceIsolation;
        XDocument doc;
        try
        {
            if (originalWs.SnapshotPath == null)
            {
                workWs = CloneWorkspaceToTemp(originalWs, out tempRoot);
                workspaceIsolation = "temp_clone";
            }
            else
            {
                workWs = originalWs;
                workspaceIsolation = "hcpp_snapshot";
            }
            doc = HcpProjectXml.LoadHcp(workWs.HcpPath);
        }
        catch (Exception ex)
        {
            LdWorkspaceTemp.TryDeleteTempRoot(tempRoot, out _);
            return new
            {
                ok = false,
                status = "failed",
                read_only = true,
                project = originalWs.ProjectName,
                hcpPath = originalWs.HcpPath,
                snapshotPath = originalWs.SnapshotPath,
                snapshotUtc = originalWs.SnapshotUtc,
                snapshotWarning = originalWs.SnapshotWarning,
                nativeWorkspaceIsolated = tempRoot != null,
                workspaceIsolation = originalWs.SnapshotPath == null ? "temp_clone" : "hcpp_snapshot",
                errorCode = LadderStructureErrorCodes.FormatUnsupported,
                error = "工程快照/清单解析失败：" + ex.Message,
                pous = Array.Empty<LdPouResult>()
            };
        }

        var allRecords = HcpProjectXml.GetFileRecords(doc).Where(HcpProjectXml.IsPouFileRecord).ToList();

        var records = new List<HcpFileRecord>();
        var missing = new List<string>();
        if (requestedPouNames.Count > 0)
        {
            foreach (string requested in requestedPouNames)
            {
                var rec = allRecords.FirstOrDefault(r => LdPouMatcher.Matches(r.Caption, r.FileName, requested));
                if (rec == null) missing.Add(requested);
                else if (!records.Contains(rec)) records.Add(rec);
            }
        }
        else
        {
            records = allRecords;
        }

        // Assemble the isolated child request. The child owns every native call; paths point at the
        // private temp copy / container snapshot, never the live source directory.
        var recordPayload = new JsonArray();
        foreach (var rec in records)
        {
            recordPayload.Add(new JsonObject
            {
                ["caption"] = rec.Caption,
                ["fileName"] = rec.FileName,
                ["fileType"] = rec.FileType,
                ["progType"] = rec.ProgType,
                ["pouId"] = rec.PouId,
                ["timerMs"] = rec.TimerMs
            });
        }

        var childArgs = new JsonObject
        {
            ["projectDir"] = workWs.ProjectDir,
            ["hcpPath"] = workWs.HcpPath,
            ["projectName"] = workWs.ProjectName,
            ["snapshotPath"] = workWs.SnapshotPath,
            ["includeRawElements"] = includeRawElements,
            ["records"] = recordPayload
        };

        JsonObject childResult;
        try
        {
            childResult = IsolatedLdStructureRunner.Run(AutoShopDir, childArgs);
        }
        catch (Exception ex)
        {
            LdWorkspaceTemp.TryDeleteTempRoot(tempRoot, out _);
            return new
            {
                ok = false,
                status = "failed",
                read_only = true,
                project = originalWs.ProjectName,
                hcpPath = originalWs.HcpPath,
                snapshotPath = originalWs.SnapshotPath,
                snapshotUtc = originalWs.SnapshotUtc,
                snapshotWarning = originalWs.SnapshotWarning,
                nativeWorkspaceIsolated = tempRoot != null,
                workspaceIsolation,
                errorCode = "E_LD_STRUCTURE_ISOLATION_FAILED",
                error = "隔离 Worker 启动/通信失败：" + ex.Message,
                pous = Array.Empty<LdPouResult>()
            };
        }

        JsonObject? resultObj = null;
        string? cleanupWarning = null;
        try
        {
            // Parent maps the child result. Isolation/timeout/exited fatal errors surface with the child
            // worker info and stderr summary; DLL path/SHA come back from the child when it initialized.
            bool isolationFatal = childResult.TryGetPropertyValue("errorCode", out var fatalCode) &&
                fatalCode?.GetValue<string>() is { } fatalCodeStr &&
                (fatalCodeStr is "E_LD_STRUCTURE_ISOLATION_FAILED" or "E_LD_STRUCTURE_WORKER_EXITED" or "E_LD_STRUCTURE_TIMEOUT");

            // Deserialize the child POU list strongly-typed (case-insensitive) instead of reading hard-coded
            // PascalCase keys; the LD-A contract is camelCase.
            List<LdPouResult> pous;
            if (childResult.TryGetPropertyValue("pous", out var pousVal) && pousVal is JsonArray pousArr)
            {
                pous = JsonSerializer.Deserialize<List<LdPouResult>>(pousArr.ToJsonString(), LdStructureJson.Options) ?? new();
            }
            else
            {
                pous = new List<LdPouResult>();
            }
            // Nodes owned by childResult must be detached (deep-cloned) before attaching them to the
            // parent response object; assigning a still-parented JsonNode throws
            // "The node already has a parent." (observed on the first real live run).
            var childFindings = childResult.TryGetPropertyValue("findings", out var fVal) ? fVal?.DeepClone() : null;
            var childUnverified = childResult.TryGetPropertyValue("unverified", out var uVal) ? uVal?.DeepClone() : null;

            // Re-add requested-but-missing POU records as managed not_found entries (no native call).
            var missingResults = missing.Select(missingName =>
            {
                var identity = new LdPouIdentity(missingName, "", "UNKNOWN", "UNKNOWN", 0, 0, 0, null);
                return LdStructureMapper.MapPou(
                    identity, null, new LdIlInfo("unavailable", null, null), null,
                    includeRawElements,
                    new[] { $"POU '{missingName}' 不在工程清单中。" },
                    new[] { "contact_coil_direction_not_resolved", "network_ordinal_inferred_not_native" },
                    LadderStructureErrorCodes.PouNotFound,
                    $"POU '{missingName}' 不存在于工程 '{originalWs.ProjectName}'。");
            }).ToList();
            pous.AddRange(missingResults);

            // Summary counts: not_ladder / empty are normal diagnostics, not errors.
            var summary = LdStructureSummary.Compute(pous);

            bool childOk = childResult.TryGetPropertyValue("ok", out var okVal) && okVal?.GetValue<bool>() == true;
            string topStatus = isolationFatal || !childOk ? "failed" : summary.ErrorCount > 0 ? "partial" : "ok";
            bool topOk = !isolationFatal && childOk && summary.ErrorCount == 0;

            var environment = childResult.TryGetPropertyValue("environment", out var envVal) ? envVal?.DeepClone() : null;
            JsonNode pousNodeOut = JsonSerializer.SerializeToNode(pous, LdStructureJson.Options) ?? new JsonArray();

            var isolationFinding = workspaceIsolation == "temp_clone"
                ? "原生会话只作用于私有临时副本；副本内可能刷新 .gvt/.csv/varid.vid 等缓存，源目录前后哈希对比仍待真实样本验证。"
                : "原生会话作用于 HcppContainer 只读快照；源目录前后哈希对比仍待真实样本验证。";

            var summaryNode = new JsonObject
            {
                ["pouCount"] = summary.PouCount,
                ["okCount"] = summary.OkCount,
                ["emptyCount"] = summary.EmptyCount,
                ["notLadderCount"] = summary.NotLadderCount,
                ["notFoundCount"] = summary.NotFoundCount,
                ["errorCount"] = summary.ErrorCount,
                ["elementCount"] = summary.ElementCount,
                ["connectorCount"] = summary.ConnectorCount,
                ["stbCount"] = summary.StbCount
            };

            resultObj = new JsonObject
            {
                ["ok"] = topOk,
                ["status"] = topStatus,
                ["read_only"] = true,
                ["project"] = originalWs.ProjectName,
                ["hcpPath"] = originalWs.HcpPath,
                ["snapshotPath"] = originalWs.SnapshotPath,
                ["snapshotUtc"] = originalWs.SnapshotUtc,
                ["snapshotWarning"] = originalWs.SnapshotWarning,
                ["nativeWorkspaceIsolated"] = true,
                ["workspaceIsolation"] = workspaceIsolation,
                ["environment"] = environment,
                ["summary"] = summaryNode,
                ["pous"] = pousNodeOut,
                ["findings"] = childFindings,
                ["unverified"] = childUnverified,
                ["isolationNote"] = isolationFinding,
                ["errorCode"] = childResult.TryGetPropertyValue("errorCode", out var ec) ? ec?.GetValue<string>() : null,
                ["error"] = childResult.TryGetPropertyValue("error", out var err) ? err?.GetValue<string>() : null
            };
        }
        finally
        {
            LdWorkspaceTemp.TryDeleteTempRoot(tempRoot, out cleanupWarning);
        }

        if (resultObj != null && cleanupWarning != null)
        {
            if (resultObj["findings"] is not JsonArray findingsArr)
            {
                findingsArr = new JsonArray();
                resultObj["findings"] = findingsArr;
            }
            findingsArr.Add(cleanupWarning);
        }
        return resultObj ?? new JsonObject
        {
            ["ok"] = false,
            ["status"] = "failed",
            ["read_only"] = true,
            ["project"] = originalWs.ProjectName,
            ["error"] = cleanupWarning ?? "LD-A 结构诊断未产生结果。"
        };
    }

    // Raw child action for IsolatedLdStructureRunner: opens the native session, decompiles IL and
    // builds the read-only snapshot for each matched record, then the child exits.
    private object HandleReadLadderStructureChild(JsonElement args)
    {
        string projectDir = GetStr(args, "projectDir") ?? "";
        string hcpPath = GetStr(args, "hcpPath") ?? "";
        string projectName = GetStr(args, "projectName") ?? "";
        string? snapshotPath = GetStr(args, "snapshotPath");
        bool includeRawElements = GetBool(args, "includeRawElements", false);

        var ws = new ProjectWorkspaceContext
        {
            ProjectDir = projectDir,
            HcpPath = hcpPath,
            ProjectName = projectName,
            SnapshotPath = snapshotPath
        };

        XDocument doc;
        bool isH530;
        try
        {
            doc = HcpProjectXml.LoadHcp(ws.HcpPath);
            isH530 = HcpProjectXml.IsH530Document(doc);
        }
        catch (Exception ex)
        {
            var earlyPayload = new
            {
                ok = false,
                environment = EnvironmentBlock(null, null, false),
                pous = Array.Empty<LdPouResult>(),
                findings = Array.Empty<string>(),
                unverified = TopUnverified(),
                errorCode = LadderStructureErrorCodes.FormatUnsupported,
                error = "工程清单解析失败：" + ex.Message
            };
            return JsonSerializer.SerializeToNode(earlyPayload, LdStructureJson.Options) ?? new JsonObject();
        }

        var records = new List<HcpFileRecord>();
        if (args.TryGetProperty("records", out var recs) && recs.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in recs.EnumerateArray())
            {
                records.Add(new HcpFileRecord(
                    Id: 0,
                    FileType: r.GetProperty("fileType").GetInt32(),
                    ProgType: r.GetProperty("progType").GetInt32(),
                    Caption: r.GetProperty("caption").GetString() ?? "",
                    Alias: "",
                    FileName: r.GetProperty("fileName").GetString() ?? "",
                    PouId: r.TryGetProperty("pouId", out var pid) ? pid.GetInt32() : 0,
                    CreateTime: "",
                    LastModifyTime: "",
                    FileDesc: "",
                    TimerMs: r.TryGetProperty("timerMs", out var tm) ? tm.GetInt32() : 0));
            }
        }

        LadderNativeEnv? env = null;
        string? envErrorCode = null;
        string? envError = null;
        NativeProjectSession? session = null;
        try
        {
            env = RequireLadderNativeEnv();
            session = OpenProjectSession(ws, doc, isH530);
        }
        catch (LadderInplaceException ex)
        {
            envErrorCode = ex.Code;
            envError = ex.Message;
        }
        catch (Exception ex)
        {
            envErrorCode = LadderStructureErrorCodes.OpenFailed;
            envError = "原生工程会话打开失败：" + ex.Message;
        }

        var results = new List<LdPouResult>();
        try
        {
            foreach (var rec in records)
                results.Add(InspectStructurePou(ws, session, env, envErrorCode, envError, rec, includeRawElements));
        }
        finally
        {
            session?.Dispose();
        }

        var findings = new List<string>();
        if (envErrorCode != null)
            findings.Add($"原生环境门禁未通过（{envErrorCode}）：未对任何 POU 产出原生结构快照。");

        var payload = new
        {
            ok = envErrorCode == null,
            environment = EnvironmentBlock(env?.ElementEntityPath, env?.ElementEntitySha256, env != null),
            pous = results,
            findings,
            unverified = TopUnverified(),
            errorCode = envErrorCode,
            error = envError
        };
        return JsonSerializer.SerializeToNode(payload, LdStructureJson.Options) ?? new JsonObject();
    }

    private object EnvironmentBlock(string? elementEntityPath, string? elementEntitySha256, bool nativeEnvAvailable) => new
    {
        autoShopVersion = AutoShopVersion,
        elementEntityPath,
        elementEntitySha256,
        elementEntityMatchesVerified = nativeEnvAvailable,
        nativeEnvAvailable
    };

    private static string[] TopUnverified() => new[]
    {
        "observed_record_structure_only",
        "contact_coil_direction_not_resolved",
        "network_ordinal_inferred_not_native",
        "logic_semantics_not_verified",
        "compile_state_not_verified",
        "online_state_not_verified"
    };

    private LdPouResult InspectStructurePou(
        ProjectWorkspaceContext ws,
        NativeProjectSession? session,
        LadderNativeEnv? env,
        string? envErrorCode,
        string? envError,
        HcpFileRecord rec,
        bool includeRawElements)
    {
        var classification = LdPouClassifier.Classify(rec.FileType, rec.ProgType, rec.FileName);
        var identity = new LdPouIdentity(
            rec.Caption, rec.FileName, classification.Language, classification.Kind,
            rec.FileType, rec.ProgType, rec.PouId, rec.ProgType == 2 ? rec.TimerMs : null);

        var baseUnverified = new List<string>
        {
            "contact_coil_direction_not_resolved",
            "network_ordinal_inferred_not_native"
        };

        if (!classification.IsLadder)
        {
            return LdStructureMapper.MapPou(
                identity, null, new LdIlInfo("unavailable", null, null), null,
                includeRawElements,
                new[] { $"POU 为 {classification.Language} {classification.Kind}，非梯形图记录，不产出 LD 结构快照。" },
                baseUnverified,
                classification.ErrorCode,
                $"POU '{rec.FileName}' 不是梯形图 (.LD/.FB/.FC) 记录。");
        }

        if (envErrorCode != null || session == null || env == null)
        {
            return LdStructureMapper.MapPou(
                identity, null, new LdIlInfo("unavailable", null, null), null,
                includeRawElements,
                new[] { $"原生环境/会话不可用（{envErrorCode}）：未产出结构快照。" },
                baseUnverified,
                envErrorCode ?? LadderStructureErrorCodes.OpenFailed,
                envError ?? "原生工程会话不可用。");
        }

        string fullPath = Path.Combine(ws.ProjectDir, rec.FileName);
        var findings = new List<string>();
        var unverified = new List<string>(baseUnverified);

        if (!File.Exists(fullPath))
            return FailPou(identity, LadderStructureErrorCodes.FileNotFound, $"LD 文件不存在：{fullPath}", findings, unverified);
        if (IsFileExclusivelyLocked(fullPath))
            return FailPou(identity, LadderStructureErrorCodes.FileLocked, $"LD 文件被其他进程独占占用：{fullPath}", findings, unverified);

        string fileSha;
        try
        {
            fileSha = Sha256FileHex(fullPath);
        }
        catch (Exception ex)
        {
            return FailPou(identity, LadderStructureErrorCodes.FormatUnsupported, "文件哈希读取失败：" + ex.Message, findings, unverified);
        }

        // IL linkage: decompile failure is a warning/unavailable field, it never blocks the element snapshot.
        string il;
        LdIlInfo ilInfo;
        try
        {
            il = DecompileLdToIl(session!, fullPath);
            if (string.IsNullOrEmpty(il))
            {
                ilInfo = new LdIlInfo("unavailable", null, null);
                findings.Add("IL 反编译为空，IL 字段标记 unavailable；元素结构快照不受影响。");
                unverified.Add("il_decompile_not_verified");
            }
            else
            {
                ilInfo = new LdIlInfo("ok", il.Length, Sha256Hex(il));
            }
        }
        catch (Exception ex)
        {
            ilInfo = new LdIlInfo("unavailable", null, null);
            findings.Add("IL 反编译异常：" + ex.Message);
            unverified.Add("il_decompile_not_verified");
            il = "";
        }

        IntPtr pLd = IntPtr.Zero;
        try
        {
            pLd = CreateLDData();
            if (!BaseDataOpen(pLd, fullPath))
                return FailPou(identity, LadderStructureErrorCodes.OpenFailed, $"BaseDataOpen 打开失败：{fullPath}", findings, unverified, fileSha, ilInfo);

            var raw = BuildReadOnlySnapshot(pLd, env!, il, out string? traverseWarning);
            if (traverseWarning != null) findings.Add(traverseWarning);

            return LdStructureMapper.MapPou(identity, fileSha, ilInfo, raw, includeRawElements, findings, unverified, null, null);
        }
        catch (LadderInplaceException ex)
        {
            return FailPou(identity, ex.Code, ex.Message, findings, unverified, fileSha, ilInfo);
        }
        catch (Exception ex)
        {
            return FailPou(identity, LadderStructureErrorCodes.FormatUnsupported, "布局/原生读取异常：" + ex.Message, findings, unverified, fileSha, ilInfo);
        }
    }

    private static LdPouResult FailPou(
        LdPouIdentity identity,
        string errorCode,
        string error,
        IReadOnlyList<string> findings,
        IReadOnlyList<string> unverified,
        string? fileSha = null,
        LdIlInfo? il = null)
    {
        return LdStructureMapper.MapPou(
            identity, fileSha, il ?? new LdIlInfo("unavailable", null, null), null,
            false, findings, unverified, errorCode, error);
    }

    /// <summary>
    /// Build the read-only raw snapshot from the opened native LD object. Reuses the validated
    /// CList traversal and STB getter path; adds no new binary parser. Element geometry/text mirror
    /// BuildLadderSnapshot's field offsets.
    /// </summary>
    private LdRawSnapshot BuildReadOnlySnapshot(IntPtr pLd, LadderNativeEnv env, string il, out string? traverseWarning)
    {
        traverseWarning = null;
        List<LadderElementRef> elems = EnumerateLadderElements(pLd, env, out int connectorCount);

        var rawElements = new List<LdRawElement>(elems.Count);
        var unknownWarnings = new List<string>();
        foreach (var e in elems)
        {
            int f4 = Marshal.ReadInt32(e.Ptr, 0x04);
            int f8 = Marshal.ReadInt32(e.Ptr, 0x08);
            int f1c = Marshal.ReadInt16(e.Ptr, 0x1C);
            int f1e = Marshal.ReadInt16(e.Ptr, 0x1E);
            string text = ReadLadderElementText(e.Ptr);
            string caption = e.Type == LadderStbElementType ? CallCStringGetter(e.Ptr, 70) : "";
            if (e.Type != LadderStbElementType && e.Type != LadderInstElementType && e.Type != LadderCompareContactElementType)
            {
                unknownWarnings.Add($"c{e.Conn}e{e.Elem}:type={e.Type},vtRva={e.VtRva}");
            }
            rawElements.Add(new LdRawElement(
                e.Conn, e.Elem, "0x" + e.VtRva.ToString("X"), e.Type,
                f4, f8, f1c, f1e, text, caption));
        }

        // Reuse the validated STB/overlap/vtCounts snapshot; includeElements=true keeps the element
        // detail path active (we still project our own raw elements above to avoid anonymous DTOs).
        LadderSnapshot snap = BuildLadderSnapshot(pLd, env, il, includeElements: true);

        var rawStbs = snap.Stbs.Select(s => new LdRawStb(
            s.Caption, s.Found, s.Conn, s.Elem, s.VtRva, s.Type,
            s.PosX, s.PosY, s.Width, s.Height,
            s.WidthFloatBits, s.HeightFloatBits, s.WidthFloat, s.HeightFloat,
            s.CodeLen, s.CodeSha256, s.CodeHead, s.Signature, s.DataSignature)).ToList();

        var rawOverlaps = snap.Overlaps.Select(o => new LdRawOverlap(o.A, o.B)).ToList();

        if (unknownWarnings.Count > 0)
        {
            traverseWarning = "存在未分类元素类型：" + string.Join("；", unknownWarnings.Take(10));
        }

        return new LdRawSnapshot(
            connectorCount, snap.IlLength, snap.IlSha256,
            snap.VtCounts, snap.TwoDBlocks, snap.CompareContacts,
            rawElements, rawStbs, rawOverlaps);
    }
}
