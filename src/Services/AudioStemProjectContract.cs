using System.IO;
using System.Text.Json;
using HandPegApp.Models;

namespace HandPegApp.Services;

// ----- Pass 6.0C: AI audio stem serialization and model path (the Services side of Models/AudioStemModels.cs) -----
// Kept out of Models (the architecture-layers golden): both read Services types, ProjectStore's JSON options and AppPaths.

/// <summary>
/// Serialization contract for stem sub-lanes in .hproj files (via <see cref="ProjectFile.Extra"/>) and standalone manifests.
/// Uses <see cref="ProjectStore.JsonOptions"/> so camelCase naming, string enums, and default skipping match every other project section.
/// </summary>
public static class AudioStemProjectContract
{
    /// <summary>JSON property name stored in <see cref="ProjectFile.Extra"/> until promoted to a direct property.</summary>
    public const string ProjectExtensionKey = "audioStemGroups";

    public static string SerializeGroup(AudioStemGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return JsonSerializer.Serialize(group, ProjectStore.JsonOptions);
    }

    public static AudioStemGroup? DeserializeGroup(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<AudioStemGroup>(json, ProjectStore.JsonOptions);
    }

    public static string SerializeGroups(IReadOnlyList<AudioStemGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        return JsonSerializer.Serialize(groups, ProjectStore.JsonOptions);
    }

    public static List<AudioStemGroup> DeserializeGroups(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<List<AudioStemGroup>>(json, ProjectStore.JsonOptions) ?? [];
    }

    public static string SerializeManifest(AudioStemManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return JsonSerializer.Serialize(manifest, ProjectStore.JsonOptions);
    }

    public static AudioStemManifest? DeserializeManifest(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<AudioStemManifest>(json, ProjectStore.JsonOptions);
    }

    /// <summary>
    /// Attaches <paramref name="groups"/> onto <paramref name="project"/>'s <see cref="ProjectFile.Extra"/> dictionary
    /// under <see cref="ProjectExtensionKey"/>; removes the key when <paramref name="groups"/> is empty.
    /// </summary>
    public static void AttachToProject(ProjectFile project, IReadOnlyList<AudioStemGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count == 0)
        {
            project.Extra?.Remove(ProjectExtensionKey);
            return;
        }

        project.Extra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        project.Extra[ProjectExtensionKey] = JsonSerializer.SerializeToElement(groups, ProjectStore.JsonOptions);
    }

    /// <summary>Reads any stem groups stored in <paramref name="project"/>'s extension data; returns empty when absent.</summary>
    public static List<AudioStemGroup> ReadFromProject(ProjectFile project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Extra is null || !project.Extra.TryGetValue(ProjectExtensionKey, out var element) || element.ValueKind != JsonValueKind.Array)
            return [];
        return element.Deserialize<List<AudioStemGroup>>(ProjectStore.JsonOptions) ?? [];
    }
}

/// <summary>Where the HTDemucs v4 ONNX model lives, shared by HandPegApp and HandPeg.AiWorker.</summary>
public static class DemucsModelPath
{
    /// <summary>
    /// Resolves the HTDemucs v4 ONNX model path: <paramref name="overridePath"/>, else <see cref="DemucsSpec.ModelPathVariable"/>, else
    /// <c>deps\models\htdemucs_v4.onnx</c>.
    /// </summary>
    public static string Resolve(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return overridePath;
        if (Environment.GetEnvironmentVariable(DemucsSpec.ModelPathVariable) is { Length: > 0 } envPath)
            return envPath;
        return Path.Combine(AppPaths.Deps, "models", DemucsSpec.DefaultModelFileName);
    }
}
