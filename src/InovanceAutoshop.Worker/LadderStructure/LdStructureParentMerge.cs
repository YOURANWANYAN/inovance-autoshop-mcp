using System.Text.Json.Nodes;

namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Helpers for assembling the parent read_ladder_structure response from the child Worker result.
/// A JsonNode still attached to childResult cannot be attached to the parent JsonObject: doing so
/// throws "The node already has a parent." (observed on the first real live run), so child nodes
/// must always be detached via DeepClone before they are merged into the parent response.
/// </summary>
public static class LdStructureParentMerge
{
    public static JsonNode? DetachChildNode(JsonObject childResult, string propertyName)
        => childResult.TryGetPropertyValue(propertyName, out var node) ? node?.DeepClone() : null;
}
