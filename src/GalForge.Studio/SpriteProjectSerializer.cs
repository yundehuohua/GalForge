using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Reads and writes the versioned GalForge composition JSON used by the CLI.</summary>
public static class SpriteProjectSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<SpriteBlendMode>(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                type =>
                {
                    if (type.Type == typeof(SpriteCompositionDefinition))
                        type.Properties.Single(p => p.Name == "schemaVersion").IsRequired = true;
                }
            }
        }
    };

    /// <summary>Serializes the definition without embedding any source pixels.</summary>
    public static string Serialize(SpriteCompositionDefinition definition) =>
        JsonSerializer.Serialize(definition, Options);

    /// <summary>Validates the schema, resource bounds, layer settings and references.</summary>
    public static Result<SpriteCompositionDefinition> Deserialize(string json)
    {
        static Result<SpriteCompositionDefinition> Invalid(string message) =>
            Result<SpriteCompositionDefinition>.Fail(DiagnosticCode.InvalidProject, message);
        if (string.IsNullOrWhiteSpace(json)) return Invalid("Empty sprite project.");
        try
        {
            var project = JsonSerializer.Deserialize<SpriteCompositionDefinition>(json, Options);
            if (project is not { SchemaVersion: 1 }) return Invalid("Unsupported sprite project version.");
            if (!SpriteGeometry.Fits(project.CanvasWidth, project.CanvasHeight))
                return Invalid("Invalid sprite canvas dimensions.");

            var groups = new HashSet<string>();
            var layers = new HashSet<string>();
            foreach (var group in project.Groups)
                if (group is null || string.IsNullOrWhiteSpace(group.GroupId) || !groups.Add(group.GroupId))
                    return Invalid("Invalid or duplicate group.");
            foreach (var layer in project.Layers)
                if (layer is null || string.IsNullOrWhiteSpace(layer.LayerId) || !layers.Add(layer.LayerId) ||
                    !SpriteGeometry.ValidLayer(layer) || layer.GroupId != null && !groups.Contains(layer.GroupId))
                    return Invalid("Invalid sprite layer or group reference.");
            return Result<SpriteCompositionDefinition>.Ok(project);
        }
        catch (JsonException e)
        {
            return Invalid(e.Message);
        }
    }

    /// <summary>Replaces the destination only after the adjacent temporary file has closed.</summary>
    public static async ValueTask SaveToFileAsync(string path, SpriteCompositionDefinition definition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".galforge-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
                await JsonSerializer.SerializeAsync(stream, definition, Options, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Loads UTF-8 JSON and reports filesystem failures separately from invalid projects.</summary>
    public static async ValueTask<Result<SpriteCompositionDefinition>> LoadFromFileAsync(string path,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Deserialize(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result<SpriteCompositionDefinition>.Fail(DiagnosticCode.IoError, e.Message, path);
        }
    }
}
