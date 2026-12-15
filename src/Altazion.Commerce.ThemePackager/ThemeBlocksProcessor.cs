using Fluid;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Altazion.Commerce.ThemePackager;

internal sealed record ThemeBlocksScan(IReadOnlyList<string> Errors);

/// <summary>
/// Inline les templates de bloc <c>blocks/&lt;code&gt;.json</c> (schéma des champs) et <c>blocks/&lt;code&gt;.liquid</c>
/// (gabarit) dans <c>config.fields</c> et <c>config.template</c> des composants <c>BlockTemplate</c> de
/// <c>theme.shared.json</c>, et contrôle le schéma et la syntaxe Fluid.
/// </summary>
/// <remarks>
/// La configuration d'un composant est un dictionnaire de chaînes : le schéma est inliné sous forme de texte JSON.
/// Le processeur part du contenu de <c>theme.shared.json</c> déjà présent dans les entrées (éventuellement modifié
/// par l'inline des skins).
/// </remarks>
internal static partial class ThemeBlocksProcessor
{
    public const string FolderName = "blocks";
    private const string SharedEntryName = "theme.shared.json";
    private const string BlockTemplateComponentType = "BlockTemplate";

    private static readonly string[] FieldTypes =
    {
        "text", "textarea", "richtext", "number", "boolean", "date", "image", "link", "choice", "entries", "group",
    };

    private static readonly FluidParser Parser = new();

    private static readonly JsonSerializerOptions OutputOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex("^[a-z][a-z0-9_-]*$")]
    private static partial Regex CodePattern();

    /// <summary>Vrai pour un fichier source de template de bloc, qui ne doit pas partir comme asset.</summary>
    public static bool IsBlockSource(string sourceDirectory, string path)
    {
        var blocksDirectory = Path.GetFullPath(Path.Combine(sourceDirectory, FolderName)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(blocksDirectory, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetExtension(path), ".liquid", StringComparison.OrdinalIgnoreCase);
    }

    public static ThemeBlocksScan Process(string sourceDirectory, List<ThemePackEntry> entries)
    {
        var errors = new List<string>();
        var index = entries.FindIndex(entry => entry.EntryName == SharedEntryName);
        if (index < 0)
            return new ThemeBlocksScan(errors);

        JsonNode? root;
        try
        {
            var bytes = entries[index].Content ?? File.ReadAllBytes(entries[index].FullPath);
            root = JsonNode.Parse(Encoding.UTF8.GetString(bytes).TrimStart('﻿'));
        }
        catch (JsonException)
        {
            // L'invalidité de theme.shared.json est signalée par le validateur.
            return new ThemeBlocksScan(errors);
        }

        var blocks = FindBlocks(root, errors);
        var blocksDirectory = Path.Combine(sourceDirectory, FolderName);
        var inlined = false;

        if (Directory.Exists(blocksDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(blocksDirectory, "*.*", SearchOption.AllDirectories)
                         .Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".liquid", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var relativePath = Path.GetRelativePath(sourceDirectory, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relativePath.Split('/').Length != 2)
                {
                    errors.Add($"{relativePath} must be named '{FolderName}/<blockCode>.json' or '{FolderName}/<blockCode>.liquid'.");
                    continue;
                }

                var code = Path.GetFileNameWithoutExtension(file);
                var block = blocks.FirstOrDefault(candidate => string.Equals(candidate.Code, code, StringComparison.OrdinalIgnoreCase));
                if (block is null)
                {
                    errors.Add($"{relativePath} has no matching BlockTemplate component in {SharedEntryName} (blockCode '{code}').");
                    continue;
                }

                var key = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "fields" : "template";
                if (!string.IsNullOrWhiteSpace(block.Config[key]?.GetValue<string>()))
                {
                    errors.Add($"{relativePath} conflicts with config.{key} of the BlockTemplate '{code}': declare it only once.");
                    continue;
                }

                var content = File.ReadAllText(file);
                if (key == "fields")
                {
                    try
                    {
                        content = JsonNode.Parse(content)?.ToJsonString(OutputOptions) ?? string.Empty;
                    }
                    catch (JsonException exception)
                    {
                        errors.Add($"{relativePath} is not valid JSON: {exception.Message}");
                        continue;
                    }
                }

                block.Config[key] = content;
                inlined = true;
            }
        }

        foreach (var block in blocks)
        {
            var label = $"BlockTemplate '{block.Code}'";
            var template = block.Config["template"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(template))
                errors.Add($"{label} has no template: add {FolderName}/{block.Code}.liquid.");
            else if (!Parser.TryParse(template, out _, out var parseError))
                errors.Add($"{label} template is not valid Fluid: {parseError}");

            var fields = block.Config["fields"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(fields))
            {
                errors.Add($"{label} has no field schema: add {FolderName}/{block.Code}.json.");
                continue;
            }

            JsonNode? schema;
            try
            {
                schema = JsonNode.Parse(fields);
            }
            catch (JsonException exception)
            {
                errors.Add($"{label} field schema is not valid JSON: {exception.Message}");
                continue;
            }

            ValidateSchema(label, schema, errors);
        }

        if (inlined && root is not null)
            entries[index] = entries[index] with { Content = new UTF8Encoding(false).GetBytes(root.ToJsonString(OutputOptions)) };

        return new ThemeBlocksScan(errors);
    }

    private static void ValidateSchema(string label, JsonNode? schema, List<string> errors)
    {
        if (schema is not JsonObject root)
        {
            errors.Add($"{label} field schema must be an object with 'label' and 'fields'.");
            return;
        }

        if (string.IsNullOrWhiteSpace(Text(root, "label")))
            errors.Add($"{label} field schema has no 'label'.");

        if (root["fields"] is not JsonArray fields)
        {
            errors.Add($"{label} field schema has no 'fields' array.");
            return;
        }

        ValidateFields(label, fields, nested: false, errors);
    }

    private static void ValidateFields(string label, JsonArray fields, bool nested, List<string> errors)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in fields)
        {
            if (node is not JsonObject field)
            {
                errors.Add($"{label}: each field must be an object.");
                continue;
            }

            var code = Text(field, "code");
            var where = $"{label} field '{code}'";
            if (string.IsNullOrWhiteSpace(code) || !CodePattern().IsMatch(code))
            {
                errors.Add($"{label}: field code '{code}' must be lowercase letters, digits, '-' or '_', starting with a letter.");
                continue;
            }

            if (!codes.Add(code))
                errors.Add($"{where} is declared twice at the same level.");
            if (code == "id" && !nested)
                errors.Add($"{where}: 'id' is reserved (block.id).");
            if (string.IsNullOrWhiteSpace(Text(field, "label")))
                errors.Add($"{where} has no label.");

            var type = Text(field, "type");
            if (type is null || !FieldTypes.Contains(type))
            {
                errors.Add($"{where} has an unknown type '{type}' (expected: {string.Join(", ", FieldTypes)}).");
                continue;
            }

            var min = Number(field, "min");
            var max = Number(field, "max");
            if (min.HasValue && max.HasValue && min > max)
                errors.Add($"{where}: 'min' is greater than 'max'.");

            switch (type)
            {
                case "choice":
                    var values = (field["options"] as JsonArray)?.OfType<JsonObject>().Select(option => Text(option, "value")).ToList();
                    if (values is null || values.Count == 0 || values.Any(string.IsNullOrWhiteSpace))
                        errors.Add($"{where}: a choice needs 'options' with a 'value' each.");
                    else if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
                        errors.Add($"{where}: option values must be unique.");
                    else if (Text(field, "default") is { } defaultValue && !values.Contains(defaultValue))
                        errors.Add($"{where}: default '{defaultValue}' is not one of the options.");
                    break;
                case "entries":
                    if (string.IsNullOrWhiteSpace(Text(field, "contentTypeId")))
                        errors.Add($"{where}: an entries field needs 'contentTypeId'.");
                    break;
                case "group":
                    if (nested)
                        errors.Add($"{where}: a group cannot contain another group.");
                    else if (field["fields"] is not JsonArray subFields || subFields.Count == 0)
                        errors.Add($"{where}: a group needs 'fields'.");
                    else
                        ValidateFields(label, subFields, nested: true, errors);
                    break;
            }
        }
    }

    private static List<BlockComponent> FindBlocks(JsonNode? root, List<string> errors)
    {
        var blocks = new List<BlockComponent>();
        if (root?["reusableComponents"] is not JsonArray components)
            return blocks;

        foreach (var component in components.OfType<JsonObject>())
        {
            if (!string.Equals(component["componentType"]?.GetValue<string>(), BlockTemplateComponentType, StringComparison.OrdinalIgnoreCase))
                continue;

            if (component["config"] is not JsonObject config || string.IsNullOrWhiteSpace(Text(config, "blockCode")))
            {
                errors.Add($"BlockTemplate component '{Text(component, "id")}' has no config.blockCode.");
                continue;
            }

            var code = Text(config, "blockCode")!;
            if (!CodePattern().IsMatch(code))
                errors.Add($"BlockTemplate '{code}': blockCode must be lowercase letters, digits, '-' or '_', starting with a letter.");
            else if (blocks.Any(block => string.Equals(block.Code, code, StringComparison.OrdinalIgnoreCase)))
                errors.Add($"BlockTemplate '{code}' is declared twice in {SharedEntryName}.");
            else
                blocks.Add(new BlockComponent(code, config));
        }

        return blocks;
    }

    private static string? Text(JsonObject node, string name)
        => node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static decimal? Number(JsonObject node, string name)
        => node[name] is JsonValue value && value.TryGetValue<decimal>(out var number) ? number : null;

    private sealed record BlockComponent(string Code, JsonObject Config);
}
