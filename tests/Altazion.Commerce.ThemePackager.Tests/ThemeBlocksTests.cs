using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TemporaryTheme = Altazion.Commerce.ThemePackager.Tests.ThemePackagerValidationTests.TemporaryTheme;

namespace Altazion.Commerce.ThemePackager.Tests;

[TestClass]
public sealed class ThemeBlocksTests
{
    private const string ValidSchema = """
    {
      "label": "Composants en alternance",
      "group": "layouts",
      "fields": [
        { "code": "title", "type": "text", "label": "Titre", "maxLength": 120 },
        { "code": "start", "type": "choice", "label": "Première image", "default": "left",
          "options": [ { "value": "left", "label": "À gauche" }, { "value": "right", "label": "À droite" } ] },
        { "code": "rows", "type": "group", "label": "Rangées", "min": 2, "max": 4,
          "fields": [
            { "code": "image", "type": "image", "label": "Image", "mandatory": true },
            { "code": "text", "type": "richtext", "label": "Texte" }
          ] }
      ]
    }
    """;

    private const string ValidTemplate = "<section>{% for row in block.rows %}<h3>{{ row.title }}</h3>{% endfor %}</section>";

    internal static string SharedJsonWithBlock(string blockCode = "feature-rows", string extraConfig = "")
        => $$"""
        {
          "reusableComponents": [
            {
              "id": "20000000-0000-0000-0000-000000000001",
              "themeId": "10000000-0000-0000-0000-000000000001",
              "tenantId": 0,
              "name": "Composants en alternance",
              "componentType": "BlockTemplate",
              "isActive": true,
              "revision": 1,
              "requestedRenderMode": "sharedFragment",
              "config": { "blockCode": "{{blockCode}}"{{extraConfig}} }
            }
          ]
        }
        """;

    private static Dictionary<string, string> Files(string? schema = ValidSchema, string? template = ValidTemplate, string code = "feature-rows")
    {
        var files = new Dictionary<string, string>();
        if (schema is not null)
            files[$"blocks/{code}.json"] = schema;
        if (template is not null)
            files[$"blocks/{code}.liquid"] = template;
        return files;
    }

    [TestMethod]
    public void Pack_inlines_the_schema_and_the_template_into_the_block_component()
    {
        using var theme = TemporaryTheme.Create(sharedJson: SharedJsonWithBlock(), additionalFiles: Files());

        var outputFile = Pack(theme);

        using var archive = ZipFile.OpenRead(outputFile);
        var shared = JsonDocument.Parse(ReadText(archive, "theme.shared.json")).RootElement;
        var config = shared.GetProperty("reusableComponents").EnumerateArray()
            .Single(component => component.GetProperty("componentType").GetString() == "BlockTemplate")
            .GetProperty("config");
        Assert.AreEqual(ValidTemplate, config.GetProperty("template").GetString());
        var schema = JsonDocument.Parse(config.GetProperty("fields").GetString()!).RootElement;
        Assert.AreEqual("Composants en alternance", schema.GetProperty("label").GetString());
        Assert.AreEqual(3, schema.GetProperty("fields").GetArrayLength());
        Assert.IsNull(archive.GetEntry("assets/blocks/feature-rows.liquid"));
        Assert.IsNull(archive.GetEntry("assets/blocks/feature-rows.json"));
    }

    [TestMethod]
    public void Pack_rejects_a_block_without_template()
        => AssertRejected(SharedJsonWithBlock(), Files(template: null), "BlockTemplate 'feature-rows' has no template");

    [TestMethod]
    public void Pack_rejects_a_block_without_schema()
        => AssertRejected(SharedJsonWithBlock(), Files(schema: null), "BlockTemplate 'feature-rows' has no field schema");

    [TestMethod]
    public void Pack_rejects_a_block_file_without_matching_component()
        => AssertRejected(SharedJsonWithBlock(), new Dictionary<string, string>(Files()) { ["blocks/other.liquid"] = "<p></p>" }, "has no matching BlockTemplate component");

    [TestMethod]
    public void Pack_rejects_a_template_declared_twice()
        => AssertRejected(SharedJsonWithBlock(extraConfig: ", \"template\": \"<p></p>\""), Files(), "declare it only once");

    [TestMethod]
    public void Pack_rejects_invalid_fluid()
        => AssertRejected(SharedJsonWithBlock(), Files(template: "{% for row in block.rows %}"), "template is not valid Fluid");

    [TestMethod]
    public void Pack_rejects_an_unknown_field_type()
        => AssertRejected(SharedJsonWithBlock(), Files(schema: """{ "label": "B", "fields": [ { "code": "x", "type": "video", "label": "X" } ] }"""), "has an unknown type 'video'");

    [TestMethod]
    public void Pack_rejects_a_nested_group()
        => AssertRejected(
            SharedJsonWithBlock(),
            Files(schema: """{ "label": "B", "fields": [ { "code": "a", "type": "group", "label": "A", "fields": [ { "code": "b", "type": "group", "label": "B", "fields": [] } ] } ] }"""),
            "a group cannot contain another group");

    [TestMethod]
    public void Pack_rejects_a_choice_default_outside_the_options()
        => AssertRejected(
            SharedJsonWithBlock(),
            Files(schema: """{ "label": "B", "fields": [ { "code": "c", "type": "choice", "label": "C", "default": "z", "options": [ { "value": "a" } ] } ] }"""),
            "default 'z' is not one of the options");

    [TestMethod]
    public void Pack_rejects_entries_without_content_type_and_duplicate_codes()
    {
        using var theme = TemporaryTheme.Create(
            sharedJson: SharedJsonWithBlock(),
            additionalFiles: Files(schema: """{ "label": "B", "fields": [ { "code": "e", "type": "entries", "label": "E" }, { "code": "e", "type": "text", "label": "E2" } ] }"""));

        var exception = Assert.ThrowsException<ThemePackagerException>(() => Pack(theme));

        StringAssert.Contains(exception.Message, "an entries field needs 'contentTypeId'");
        StringAssert.Contains(exception.Message, "is declared twice at the same level");
    }

    private static string Pack(TemporaryTheme theme)
    {
        var outputFile = Path.Combine(theme.RootDirectory, "blocks.altztheme");
        ThemePackager.Pack(new PackCommandOptions
        {
            SourceDirectory = theme.SourceDirectory,
            OutputFile = outputFile,
        });

        return outputFile;
    }

    private static void AssertRejected(string sharedJson, IReadOnlyDictionary<string, string> files, string expectedMessage)
    {
        using var theme = TemporaryTheme.Create(sharedJson: sharedJson, additionalFiles: files);

        var exception = Assert.ThrowsException<ThemePackagerException>(() => Pack(theme));
        StringAssert.Contains(exception.Message, expectedMessage);
    }

    private static string ReadText(ZipArchive archive, string entryName)
    {
        using var reader = new StreamReader(archive.GetEntry(entryName)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
