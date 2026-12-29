using System.Text;
using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>What an item created without a definition contains, as a new item in the Fabric portal would.</summary>
public static class DefaultDefinitions
{
    private const string Schemas = "https://developer.microsoft.com/json-schemas/fabric/item";

    private const string Ipynb = """
        {
          "nbformat": 4,
          "nbformat_minor": 5,
          "cells": [
            {
              "cell_type": "code",
              "source": [
                "# Welcome to your new notebook\n",
                "# Type here in the cell editor to add code!\n"
              ],
              "execution_count": null,
              "outputs": [],
              "metadata": {}
            }
          ],
          "metadata": {
            "language_info": {
              "name": "python"
            }
          }
        }
        """;

    private const string NotebookSource = """
        # Fabric notebook source

        # METADATA ********************

        # META {
        # META   "kernel_info": {
        # META     "name": "synapse_pyspark"
        # META   },
        # META   "dependencies": {}
        # META }

        # CELL ********************

        # Welcome to your new notebook
        # Type here in the cell editor to add code!

        # METADATA ********************

        # META {
        # META   "language": "python",
        # META   "language_group": "synapse_pyspark"
        # META }

        """;

    private const string SparkCompute = """
        enable_native_execution_engine: false
        driver_cores: 8
        driver_memory: 56g
        executor_cores: 8
        executor_memory: 56g
        dynamic_executor_allocation:
          enabled: true
          min_executors: 1
          max_executors: 9
        runtime_version: 1.3

        """;

    /// <summary>Returns the default definition, or null for kinds that cannot exist without one.</summary>
    /// <param name="format">The wanted format, for kinds with several.</param>
    public static Definition? For(Item item, string? format) => item.Type switch
    {
        "DataPipeline" => Build(("pipeline-content.json", """
            {
              "properties": {
                "activities": []
              }
            }
            """)),
        "Dataflow" => Build(
            ("queryMetadata.json", $$"""
            {
              "formatVersion": "202502",
              "name": "{{JsonEncodedText.Encode(item.DisplayName)}}",
              "queryGroups": [],
              "queriesMetadata": {},
              "connections": []
            }
            """),
            ("mashup.pq", "section Section1;\n")),
        "Environment" => Build(("Setting/Sparkcompute.yml", SparkCompute)),
        Lakehouses.ItemType => Lakehouse(null),
        "Notebook" => format == "ipynb"
            ? Build(("artifact.content.ipynb", Ipynb)) with { Format = format }
            : Build(("notebook-content.py", NotebookSource)) with { Format = "fabricGitSource" },
        "OrgApp" => Build(("definition.json", """
            {
              "elements": []
            }
            """)),
        "UserDataFunction" => Build(
            ("definition.json", $$"""
            {
              "$schema": "{{Schemas}}/userDataFunction/definition/1.1.0/schema.json",
              "runtime": "PYTHON",
              "connectedDataSources": [],
              "functions": [],
              "libraries": {
                "public": [],
                "private": []
              }
            }
            """),
            ("function_app.py", ""),
            ("resources/functions.json", "{}")),
        "VariableLibrary" => Build(
            ("variables.json", $$"""
            {
              "$schema": "{{Schemas}}/variableLibrary/definition/variables/1.0.0/schema.json",
              "variables": []
            }
            """),
            ("settings.json", $$"""
            {
              "$schema": "{{Schemas}}/variableLibrary/definition/settings/1.0.0/schema.json",
              "valueSetsOrder": []
            }
            """)),
        _ => null,
    };

    /// <summary>An empty lakehouse, whose Git integration covers shortcuts but not access roles.</summary>
    public static Definition Lakehouse(string? defaultSchema)
    {
        var definition = Build(
            (Lakehouses.MetadataPath, defaultSchema is null ? "{}" : $$"""{"defaultSchema":"{{JsonEncodedText.Encode(defaultSchema)}}"}"""),
            ("shortcuts.metadata.json", "[]"),
            ("alm.settings.json", """
                {
                  "version": "1.0.1",
                  "objectTypes": [
                    {
                      "name": "Shortcuts",
                      "state": "Enabled",
                      "subObjectTypes": [
                        { "name": "Shortcuts.OneLake", "state": "Enabled" },
                        { "name": "Shortcuts.AdlsGen2", "state": "Enabled" },
                        { "name": "Shortcuts.Dataverse", "state": "Enabled" },
                        { "name": "Shortcuts.AmazonS3", "state": "Enabled" },
                        { "name": "Shortcuts.S3Compatible", "state": "Enabled" },
                        { "name": "Shortcuts.GoogleCloudStorage", "state": "Enabled" }
                      ]
                    },
                    { "name": "DataAccessRoles", "state": "Disabled" }
                  ]
                }
                """));
        return definition with { Format = Lakehouses.Format };
    }

    // Raw strings take the line endings of this file, which depend on the checkout.
    private static Definition Build(params (string Path, string Text)[] parts) => new(
        null, [.. parts.Select(part => new DefinitionPart(part.Path, Encoding.UTF8.GetBytes(part.Text.ReplaceLineEndings("\n"))))]);
}
