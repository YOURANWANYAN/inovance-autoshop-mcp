using System.Xml.Linq;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class PouNodeAndLockGuardTests
{
    [Fact]
    public void UpsertFileNode_MainLdRequest_ReusesExistingMainNodeAndPreservesProgType0()
    {
        var doc = new XDocument(new XElement("Project",
            HcpProjectXml.MakeFileNode(1, 1, 0, "MAIN", "MAIN.LD", 0),
            HcpProjectXml.MakeFileNode(2, 1, 1, "SBR_A", "SBR_A.LD", 1)));

        HcpFileRecord rec = HcpProjectXml.UpsertFileNode(doc, fileType: 80, progType: 1, caption: "MAIN", fileName: "MAIN.ST");

        Assert.Equal(1, rec.Id);
        Assert.Equal(80, rec.FileType);
        Assert.Equal(0, rec.ProgType);
        Assert.Equal("MAIN.ST", rec.FileName);
        Assert.Equal(2, doc.Root!.Elements("file").Count());
        Assert.Single(doc.Root.Elements("file"), e => e.Element("ProgType")?.Value == "0");
    }

    [Fact]
    public void UpsertFileNode_DuplicatePouNameAcrossFileTypes_ThrowsPouNameConflict()
    {
        var doc = new XDocument(new XElement("Project",
            HcpProjectXml.MakeFileNode(1, 1, 0, "MAIN", "MAIN.LD", 0),
            HcpProjectXml.MakeFileNode(2, 81, 7, "报警", "报警.FB", -1)));

        ToolErrorException ex = Assert.Throws<ToolErrorException>(() =>
            HcpProjectXml.UpsertFileNode(doc, fileType: 80, progType: 1, caption: "报警", fileName: "报警.ST"));

        Assert.Equal(TransactionCodes.PouNameConflict, ex.Code);
        Assert.Contains("POU_NAME_CONFLICT", ex.Message);
        Assert.Equal(2, doc.Root!.Elements("file").Count());
    }

    [Fact]
    public void UpsertFileNode_SameCaptionNonPouResource_DoesNotBlockNewPou()
    {
        var doc = new XDocument(new XElement("Project",
            HcpProjectXml.MakeFileNode(1, 41, 3, "MAIN", "MAIN.mon", -1)));

        HcpFileRecord rec = HcpProjectXml.UpsertFileNode(doc, fileType: 80, progType: 1, caption: "MAIN", fileName: "MAIN.ST");

        Assert.Equal("MAIN.ST", rec.FileName);
        Assert.Equal(2, doc.Root!.Elements("file").Count());
    }

    [Fact]
    public void ReviewRules_ValidPouNodesAndNonPouDuplicate_NoFindings()
    {
        var model = new ProjectModel
        {
            HcpFileRecords = new List<HcpFileRecord>
            {
                new(1, 1, 0, "MAIN", "MAIN", "MAIN.LD", 0, "", "", ""),
                new(2, 80, 1, "SBR_A", "SBR_A", "SBR_A.ST", 1, "", "", ""),
                new(3, 81, 7, "FB_A", "FB_A", "FB_A.FB", -1, "", "", ""),
                new(4, 46, 8, "FC_A", "FC_A", "FC_A.FC", -1, "", "", ""),
                new(5, 41, 3, "MAIN", "MAIN", "MAIN.mon", -1, "", "", "")
            }
        };

        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model,
            new[] { ReviewRuleIds.PouNameDuplicate, ReviewRuleIds.PouNodeInvalid });

        Assert.Empty(findings);
    }

    [Fact]
    public void ReviewRules_CleanMainDuplicateFlagsPouNameDuplicate()
    {
        var model = new ProjectModel
        {
            HcpFileRecords = new List<HcpFileRecord>
            {
                new(1, 1, 0, "MAIN", "MAIN", "MAIN.LD", 0, "", "", ""),
                new(2, 81, 7, "报警", "报警", "报警.FB", -1, "", "", ""),
                new(14, 80, 1, "MAIN", "MAIN", "MAIN.ST", 0, "", "", "")
            }
        };

        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model, new[] { ReviewRuleIds.PouNameDuplicate });

        ReviewFinding f = Assert.Single(findings);
        Assert.Equal(ReviewRuleIds.PouNameDuplicate, f.RuleId);
        Assert.Contains("MAIN", f.Message);
        Assert.Contains("MAIN.ST", f.Message);
    }

    [Fact]
    public void ReviewRules_MutatedPouNodeMetadataFlagsPouNodeInvalid()
    {
        var model = new ProjectModel
        {
            HcpFileRecords = new List<HcpFileRecord>
            {
                new(1, 1, 0, "MAIN", "MAIN", "MAIN.LD", 0, "", "", ""),
                new(2, 81, 1, "报警", "报警", "报警.FB", -1, "", "", ""),
                new(3, 81, 7, "报警PID", "报警PID", "报警PID.FB", 0, "", "", ""),
                new(4, 81, 7, "报警FC", "报警FC", "报警FC.FB", -1, "", "", "")
            }
        };

        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model, new[] { ReviewRuleIds.PouNodeInvalid });

        Assert.Contains(findings, f => f.File == "报警.FB" && f.Message.Contains("ProgType=1"));
        Assert.Contains(findings, f => f.File == "报警PID.FB" && f.Message.Contains("POUID=-1"));
        Assert.DoesNotContain(findings, f => f.File == "报警FC.FB" && f.Message.Contains("does not match .FB"));
    }

    [Fact]
    public void ReviewRules_DuplicateHcpFileIdsFlagsPouNodeInvalid()
    {
        var model = new ProjectModel
        {
            HcpFileRecords = new List<HcpFileRecord>
            {
                new(1, 1, 0, "MAIN", "MAIN", "MAIN.LD", 0, "", "", ""),
                new(1, 81, 7, "报警", "报警", "报警.FB", -1, "", "", ""),
                new(3, 41, 3, "MAIN", "MAIN", "MAIN.mon", -1, "", "", "")
            }
        };

        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model, new[] { ReviewRuleIds.PouNodeInvalid });

        ReviewFinding f = Assert.Single(findings);
        Assert.Equal(ReviewRuleIds.PouNodeInvalid, f.RuleId);
        Assert.Equal("warning", f.Severity);
        Assert.Contains("Duplicate .hcp file id 1", f.Message);
        Assert.Contains("MAIN.LD", f.Message);
        Assert.Contains("报警.FB", f.Message);
    }

    [Fact]
    public void ReviewRules_MultipleMainNodesFlagsPouNodeInvalid()
    {
        var model = new ProjectModel
        {
            HcpFileRecords = new List<HcpFileRecord>
            {
                new(1, 1, 0, "MAIN", "MAIN", "MAIN.LD", 0, "", "", ""),
                new(2, 80, 0, "MAIN_OLD", "MAIN_OLD", "MAIN_OLD.ST", 0, "", "", "")
            }
        };

        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model, new[] { ReviewRuleIds.PouNodeInvalid });

        Assert.Contains(findings, f => f.Message.Contains("Multiple main program nodes"));
    }

    [Fact]
    public void ProjectWriteLock_ExternallyLockedHcp_ReturnsProjectInUseThenRecovers()
    {
        string root = Path.Combine(Path.GetTempPath(), "inovance_lock_guard_" + Guid.NewGuid().ToString("N")[..8]);
        string proj = Path.Combine(root, "proj");
        string locks = Path.Combine(root, "locks");
        Directory.CreateDirectory(proj);
        string hcp = Path.Combine(proj, "p.hcp");
        File.WriteAllBytes(hcp, new byte[] { 1, 2, 3, 4 });
        try
        {
            using (var hold = new FileStream(hcp, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                ProjectWriteLock? locked = ProjectWriteLock.TryAcquireEx(
                    locks, proj, "test", new[] { hcp }, out string? err, out string? code);
                Assert.Null(locked);
                Assert.Equal(TransactionCodes.ProjectInUse, code);
                Assert.Contains("PROJECT_IN_USE_BY_AUTOSHOP", err);
            }

            ProjectWriteLock? ok = ProjectWriteLock.TryAcquireEx(
                locks, proj, "test", new[] { hcp }, out string? err2, out string? code2);
            Assert.NotNull(ok);
            Assert.Null(err2);
            Assert.Null(code2);
            ok!.Dispose();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
