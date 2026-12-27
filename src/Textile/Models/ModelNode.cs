using Textile.Core;

namespace Textile.Models;

/// <summary>One object of a semantic model, independent of the format it came from.</summary>
public sealed class ModelNode(ModelType type)
{
    public ModelType Type { get; } = type;

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// Values by TMDL property name, in TMDL's spelling but without quotes: <c>true</c>, numbers and
    /// words as text. References are in <see cref="References"/>.
    /// </summary>
    public Dictionary<string, string> Values { get; } = [];

    /// <summary>References by property name, each a path of names.</summary>
    public Dictionary<string, List<string[]>> References { get; } = [];

    public List<ModelNode> Children { get; } = [];

    public IEnumerable<ModelNode> All(string keyword) => Children.Where(child => child.Type.Keyword == keyword);

    /// <summary>Whether TMDL calls the type by this keyword, in any case.</summary>
    public static bool IsKeyword(ModelType type, string keyword) =>
        string.Equals(type.Keyword, keyword, StringComparison.OrdinalIgnoreCase)
        || string.Equals(type.Alias, keyword, StringComparison.OrdinalIgnoreCase);

    public ModelNode? Find(string keyword) => Children.Find(child => child.Type.Keyword == keyword);
}

/// <summary>A model that textile cannot convert. Nothing is ever left out silently.</summary>
public sealed class ModelFormatException(string message) : Exception(message)
{
    public ApiException ToApiException() => ApiException.NotEmulated($"converting this semantic model: {Message}");
}
