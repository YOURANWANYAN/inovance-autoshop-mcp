namespace InovanceAutoshop.Worker;

// Plain-text normalization rules for ST code written into H530 POU text stores. Kept free of
// native dependencies so the unit-test project can link this file directly.
public static class StTextNormalization
{
    // Strips leading U+FEFF (a UTF-8 BOM decoded into a string becomes this code point) and
    // normalizes line endings to CRLF. AutoShop's ST compiler treats a leading U+FEFF as part of
    // the first token and reports a line-1 syntax error, so it must never reach the POU text.
    public static string NormalizeStCode(string? s) =>
        (s ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
}
