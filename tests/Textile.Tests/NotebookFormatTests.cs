using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class NotebookFormatTests() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    private const string Ipynb = """
        {"nbformat":4,"nbformat_minor":5,"metadata":{"kernel_info":{"name":"synapse_pyspark"},"language_info":{"name":"python"},
          "nteract":{"version":"1"},"dependencies":{"lakehouse":{"default_lakehouse_name":"Łódź & <co>"}}},
        "cells":[
          {"cell_type":"markdown","metadata":{},"source":["# Title\n","\n","text\n"],"attachments":{"a.png":{"image/png":"AAAA"}}},
          {"cell_type":"code","execution_count":3,"outputs":[{"output_type":"stream","name":"stdout","text":"hi"}],
           "metadata":{"tags":["parameters"],"editable":true,"run_control":{"frozen":false},"microsoft":{"language":"python","language_group":"synapse_pyspark"}},
           "source":"days = 7"},
          {"cell_type":"code","metadata":{},"source":["%%sql\n","\n","select 1"]},
          {"cell_type":"code","metadata":{},"source":["%pip install x\n"]}]}
        """;

    // The layout follows notebooks that Fabric exported to public Git repositories.
    private const string Source = """
        # Fabric notebook source

        # METADATA ********************

        # META {
        # META   "kernel_info": {
        # META     "name": "synapse_pyspark"
        # META   },
        # META   "dependencies": {
        # META     "lakehouse": {
        # META       "default_lakehouse_name": "Łódź & <co>"
        # META     }
        # META   }
        # META }

        # MARKDOWN ********************

        # # Title
        #~
        # text


        # ATTACHMENTS ********************

        # ATTA {
        # ATTA   "a.png": {
        # ATTA     "image/png": "AAAA"
        # ATTA   }
        # ATTA }

        # PARAMETERS CELL ********************

        days = 7

        # METADATA ********************

        # META {
        # META   "language": "python",
        # META   "language_group": "synapse_pyspark",
        # META   "frozen": false,
        # META   "editable": true
        # META }

        # CELL ********************

        # MAGIC %%sql
        # MAGIC~
        # MAGIC select 1

        # METADATA ********************

        # META {
        # META   "language": "sparksql",
        # META   "language_group": "synapse_pyspark"
        # META }

        # CELL ********************

        %pip install x


        # METADATA ********************

        # META {
        # META   "language": "python",
        # META   "language_group": "synapse_pyspark"
        # META }

        """;

    [Fact]
    public async Task Ipynb_is_returned_as_source()
    {
        var (path, text) = await ConvertAsync("artifact.content.ipynb", Ipynb, "fabricGitSource");
        Assert.Equal("notebook-content.py", path);
        Assert.Equal(Expected(Source), text);
    }

    [Fact]
    public async Task Source_is_returned_as_ipynb_and_back()
    {
        var (path, text) = await ConvertAsync("notebook-content.py", Expected(Source), "ipynb");
        Assert.Equal("artifact.content.ipynb", path);
        var notebook = JsonElement.Parse(text);
        var cells = notebook.GetProperty("cells").EnumerateArray().ToArray();
        Assert.Equal(["markdown", "code", "code", "code"], cells.Select(cell => cell.GetProperty("cell_type").GetString()));
        Assert.Equal(["# Title\n", "\n", "text\n"], Lines(cells[0]));
        Assert.Equal("AAAA", cells[0].GetProperty("attachments").GetProperty("a.png").GetProperty("image/png").GetString());
        Assert.Equal(["days = 7"], Lines(cells[1]));
        Assert.Equal("parameters", cells[1].GetProperty("metadata").GetProperty("tags")[0].GetString());
        Assert.False(cells[1].GetProperty("metadata").GetProperty("run_control").GetProperty("frozen").GetBoolean());
        Assert.Equal(["%%sql\n", "\n", "select 1"], Lines(cells[2]));
        Assert.Equal("sparksql", cells[2].GetProperty("metadata").GetProperty("microsoft").GetProperty("language").GetString());
        Assert.Equal(0, cells[3].GetProperty("outputs").GetArrayLength());
        Assert.Equal("synapse_pyspark", notebook.GetProperty("metadata").GetProperty("kernel_info").GetProperty("name").GetString());

        Assert.Equal(Expected(Source), (await ConvertAsync(path, text, "fabricGitSource")).Text);
    }

    [Theory]
    [InlineData("sql", "--", "sqldatawarehouse", "sql")]
    [InlineData("sql", "--", "synapse_pyspark", "sparksql")]
    [InlineData("scala", "//", "synapse_pyspark", "scala")]
    [InlineData("r", "#", "synapse_pyspark", "r")]
    [InlineData("py", "#", "jupyter", "python")]
    public async Task Each_language_has_its_own_file_and_comment_sign(string extension, string comment, string kernel, string language)
    {
        var source = Expected($$"""
            # Fabric notebook source

            # METADATA ********************

            # META {
            # META   "kernel_info": {
            # META     "name": "{{kernel}}"
            # META   },
            # META   "dependencies": {}
            # META }

            # MARKDOWN ********************

            # Text

            # CELL ********************

            x

            # METADATA ********************

            # META {
            # META   "language": "{{language}}",
            # META   "language_group": "{{(kernel == "jupyter" ? "jupyter_python" : kernel)}}"
            # META }

            """).Replace("# ", $"{comment} ", StringComparison.Ordinal);
        var (path, text) = await ConvertAsync($"notebook-content.{extension}", source, "ipynb");
        Assert.Equal(language, JsonElement.Parse(text).GetProperty("metadata").GetProperty("language_info").GetProperty("name").GetString());
        Assert.Equal(($"notebook-content.{extension}", source), await ConvertAsync(path, text, "fabricGitSource"));
    }

    [Fact]
    public async Task Hand_written_sources_are_understood()
    {
        const string Loose = "\uFEFF# Fabric notebook source\r\n# CELL ********************\r\nx = 1\r\n# MARKDOWN ********************\r\n\r\n# a\r\n#\r\n# b";
        var cells = JsonElement.Parse((await ConvertAsync("notebook-content.py", Loose, "ipynb")).Text).GetProperty("cells");
        Assert.Equal("x = 1", string.Concat(Lines(cells[0])).TrimEnd());
        Assert.Equal("python", cells[0].GetProperty("metadata").GetProperty("microsoft").GetProperty("language").GetString());
        Assert.Equal(["a\n", "\n", "b"], Lines(cells[1]));
    }

    [Fact]
    public async Task Other_parts_are_kept()
    {
        var item = await CreateNotebookAsync(("artifact.content.ipynb", Payloads.Notebook), ("notebook-settings.json", "{}"));
        var parts = (await SendAsync(HttpStatusCode.OK, "POST", $"{item}/getDefinition")).GetProperty("definition").GetProperty("parts");
        Assert.Equal(["notebook-content.py", "notebook-settings.json", ".platform"],
            parts.EnumerateArray().Select(part => part.GetProperty("path").GetString()));
    }

    [Theory]
    [InlineData("artifact.content.ipynb", "{}")]
    [InlineData("artifact.content.ipynb", """{"cells":[{"cell_type":"raw","source":"x"}]}""")]
    [InlineData("artifact.content.ipynb", """{"cells":[{"cell_type":"code","source":[1]}]}""")]
    [InlineData("artifact.content.ipynb", """{"cells":[1]}""")]
    [InlineData("notebook-content.py", "print(1)")]
    [InlineData("notebook-content.py", "# Fabric notebook source\n\n# RAW ********************\n\nx\n")]
    [InlineData("notebook-content.py", "# Fabric notebook source\n\n# METADATA ********************\n\n# META {\n")]
    [InlineData("notebook-content.py", "# Fabric notebook source\n\n# CELL ********************\n\nx\n\n# METADATA ********************\n\n# META []\n")]
    public async Task Unclear_notebooks_are_refused(string path, string text)
    {
        var item = await CreateNotebookAsync((path, text));
        var format = path.EndsWith(".ipynb", StringComparison.Ordinal) ? "fabricGitSource" : "ipynb";
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST", $"{item}/getDefinition?format={format}");
    }

    private static string Expected(string text) => text.ReplaceLineEndings("\n").Replace('~', ' ');

    private static string[] Lines(JsonElement cell) =>
        [.. cell.GetProperty("source").EnumerateArray().Select(line => line.GetString()!)];

    private async Task<(string Path, string Text)> ConvertAsync(string path, string text, string format)
    {
        var item = await CreateNotebookAsync((path, text));
        var definition = (await SendAsync(HttpStatusCode.OK, "POST", $"{item}/getDefinition?format={format}")).GetProperty("definition");
        Assert.Equal(format, definition.GetProperty("format").GetString());
        var part = definition.GetProperty("parts")[0];
        return (part.GetProperty("path").GetString()!, Encoding.UTF8.GetString(part.GetProperty("payload").GetBytesFromBase64()));
    }

    private async Task<string> CreateNotebookAsync(params (string Path, string Text)[] parts)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync(Guid.NewGuid().ToString())}/items";
        return $"{root}/{await CreateAsync(root, Payloads.Create("Notebook", "N", Payloads.Definition(null, parts)))}";
    }
}
