namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Read-only structure error codes for the LD-A ladder structure tool. Codes mirror the
/// existing <c>LadderInplaceException</c> style; read-only inspection never mutates the source
/// project, the POU file, or the native session.
/// </summary>
public static class LadderStructureErrorCodes
{
    /// <summary>The requested POU name is not present in the project HCP record list.</summary>
    public const string PouNotFound = "E_POU_NOT_FOUND";

    /// <summary>The POU is not a ladder (.LD/.FB/.FC) record for this inspection.</summary>
    public const string NotLadder = "E_NOT_LADDER";

    /// <summary>The on-disk POU file is missing.</summary>
    public const string FileNotFound = "E_FILE_NOT_FOUND";

    /// <summary>The on-disk POU file is held exclusively by another process.</summary>
    public const string FileLocked = "E_FILE_LOCKED";

    /// <summary>Native BaseDataOpen failed to open the ladder data object.</summary>
    public const string OpenFailed = "E_OPEN_FAILED";

    /// <summary>Native decompile to IL failed or returned empty; IL fields are unavailable.</summary>
    public const string IlReadFailed = "E_IL_READ_FAILED";

    /// <summary>Unrecognized element type / vtable RVA / layout; the element is reported as unknown.</summary>
    public const string FormatUnsupported = "E_LADDER_FORMAT_UNSUPPORTED";

    /// <summary>A requested conn/elem/elementId could not be located in the observed snapshot.</summary>
    public const string ElementNotFound = "E_LADDER_ELEMENT_NOT_FOUND";

    /// <summary>File / IL / STB code hash does not match the in-session baseline (concurrent edit).</summary>
    public const string HashMismatch = "E_LADDER_HASH_MISMATCH";

    /// <summary>Network membership / element location is ambiguous and cannot be reported as certain.</summary>
    public const string DispatchUncertain = "E_LADDER_DISPATCH_UNCERTAIN";

    /// <summary>Required native module / version / template gate failed (ElementEntity.dll SHA etc.).</summary>
    public const string NativeModuleMissing = "E_NATIVE_MODULE_MISSING";
    public const string NativeVersionMismatch = "E_NATIVE_VERSION_MISMATCH";
    public const string NativeIatMismatch = "E_NATIVE_IAT_MISMATCH";
    public const string NativeTemplateMismatch = "E_NATIVE_TEMPLATE_MISMATCH";
}
