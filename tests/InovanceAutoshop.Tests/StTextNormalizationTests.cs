using Xunit;

namespace InovanceAutoshop.Tests;

public class StTextNormalizationTests
{
    [Fact]
    public void NormalizeStCode_StripsLeadingBom()
    {
        Assert.Equal("iOut := iIn;", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("\uFEFFiOut := iIn;"));
        Assert.Equal("a\r\nb", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("\uFEFF\uFEFFa\r\nb"));
    }

    [Fact]
    public void NormalizeStCode_KeepsBomThatIsNotLeading()
    {
        Assert.Equal("a\uFEFFb", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("a\uFEFFb"));
    }

    [Fact]
    public void NormalizeStCode_NormalizesLineEndingsToCrlf()
    {
        Assert.Equal("a\r\nb\r\nc", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("a\nb\r\nc"));
        Assert.Equal("a\r\nb\r\nc", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("a\rb\rc"));
        Assert.Equal("", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode(null));
    }

    [Fact]
    public void NormalizeStCode_LeavesPlainCodeUnchanged()
    {
        const string code = "IF a THEN\r\n    b := 1;\r\nEND_IF;";
        Assert.Equal(code, InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode(code));
    }
}
