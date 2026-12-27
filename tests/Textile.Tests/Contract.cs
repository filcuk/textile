using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Textile.Tests;

/// <summary>Microsoft's published specifications, trimmed by <c>specs/update.py</c>.</summary>
internal static class Contract
{
    private static readonly Operation[] Operations = [.. Load("fabric"), .. Load("powerbi")];

    public static bool Describes(string method, string path) => Find(method, path) is not null;

    /// <summary>Fails the test if a response breaks the specification of its operation.</summary>
    public static void Check(string method, string path, HttpResponseMessage response, byte[] body)
    {
        if (Find(method, path) is not { } operation || response.StatusCode == HttpStatusCode.NotImplemented)
        {
            return;
        }

        var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        var call = $"{method} {path} -> {status}";
        if (!operation.Responses.TryGetProperty(status, out var expected)
            && !(status[0] is '4' or '5' && operation.Responses.TryGetProperty("default", out expected)))
        {
            // The Power BI specification does not describe errors at all.
            Assert.True(status[0] is '4' or '5', $"{call}: the specification has no such status");
            return;
        }

        if (status[0] == '2')
        {
            CheckHeaders(call, response, expected);
        }

        var schema = expected.GetProperty("schema");
        if (schema.ValueKind == JsonValueKind.Null)
        {
            Assert.True(body.Length == 0, $"{call}: the specification has no body");
        }
        else if (!(schema.TryGetProperty("type", out var type) && type.ValueEquals("file")))
        {
            using var document = JsonDocument.Parse(body);
            new Validator(operation.Definitions, call).Check(schema, document.RootElement, "$");
        }
    }

    private static void CheckHeaders(string call, HttpResponseMessage response, JsonElement expected)
    {
        // A finished operation has no next poll, and an update no result to point to.
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return;
        }

        foreach (var header in expected.GetProperty("headers").EnumerateArray())
        {
            Assert.True(response.Headers.Contains(header.GetString()!), $"{call}: header {header.GetString()} is missing");
        }
    }

    // Literal segments win over parameters, as in "jobs/instances" and "jobs/{jobType}".
    private static Operation? Find(string method, string path) => Operations
        .Where(operation => operation.Method.Equals(method, StringComparison.OrdinalIgnoreCase) && operation.Path.IsMatch(path))
        .MinBy(operation => operation.Parameters);

    private static IEnumerable<Operation> Load(string name)
    {
        var root = JsonElement.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "specs", $"{name}.json")));
        var definitions = root.GetProperty("definitions");
        foreach (var path in root.GetProperty("paths").EnumerateObject())
        {
            var pattern = Regex.Replace(Regex.Escape(path.Name), @"\\\{[^}]+}", "[^/]+");
            foreach (var method in path.Value.EnumerateObject())
            {
                yield return new Operation(
                    method.Name, new Regex($"^{pattern}/?$", RegexOptions.IgnoreCase), path.Name.Count(character => character == '{'),
                    method.Value, definitions);
            }
        }
    }

    private sealed record Operation(string Method, Regex Path, int Parameters, JsonElement Responses, JsonElement Definitions);

    /// <summary>Checks the parts of JSON Schema that the specifications use.</summary>
    private sealed class Validator(JsonElement definitions, string call)
    {
        public void Check(JsonElement schema, JsonElement value, string at)
        {
            var properties = new Dictionary<string, JsonElement>();
            var required = new HashSet<string>();
            var open = false;
            foreach (var part in Flatten(schema, value, []))
            {
                CheckSelf(part, value, at);
                foreach (var property in Members(part, "properties"))
                {
                    properties[property.Name] = property.Value;
                }

                if (part.TryGetProperty("required", out var names))
                {
                    required.UnionWith(names.EnumerateArray().Select(name => name.GetString()!));
                }

                open |= part.TryGetProperty("additionalProperties", out _);
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var name in required)
            {
                Assert.True(value.TryGetProperty(name, out var found) && found.ValueKind != JsonValueKind.Null,
                    $"{call}: {at}.{name} is required");
            }

            foreach (var property in value.EnumerateObject())
            {
                var place = $"{at}.{property.Name}";
                if (!properties.TryGetValue(property.Name, out var expected))
                {
                    Assert.True(open || properties.Count == 0, $"{call}: {place} is not in the specification");
                }
                else if (property.Value.ValueKind != JsonValueKind.Null)
                {
                    // Microsoft's own examples send null for optional properties.
                    Check(expected, property.Value, place);
                }
            }
        }

        private void CheckSelf(JsonElement schema, JsonElement value, string at)
        {
            var type = Text(schema, "type");
            var matches = type switch
            {
                "object" => value.ValueKind == JsonValueKind.Object,
                "array" => value.ValueKind == JsonValueKind.Array,
                "string" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "number" => value.ValueKind == JsonValueKind.Number,
                _ => true,
            };
            Assert.True(matches, $"{call}: {at} should be of type {type}, not {value.ValueKind}");

            if (value.ValueKind == JsonValueKind.String)
            {
                var valid = Text(schema, "format") switch
                {
                    "uuid" => value.TryGetGuid(out _),
                    "date-time" => DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, out _),
                    _ => true,
                };
                Assert.True(valid, $"{call}: {at} is not a valid {Text(schema, "format")}: {value}");
                Assert.True(!schema.TryGetProperty("enum", out var allowed)
                    || allowed.EnumerateArray().Any(entry => entry.ValueEquals(value.GetString())),
                    $"{call}: {at} has an unknown value: {value}");
            }

            if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
            {
                foreach (var (index, entry) in value.EnumerateArray().Index())
                {
                    Check(items, entry, $"{at}[{index}]");
                }
            }
        }

        /// <summary>The schema itself and everything it refers to or extends.</summary>
        private IEnumerable<JsonElement> Flatten(JsonElement schema, JsonElement value, HashSet<string> seen)
        {
            if (Text(schema, "$ref") is { } reference)
            {
                if (!seen.Add(reference))
                {
                    return [];
                }

                schema = definitions.GetProperty(reference);
            }

            IEnumerable<JsonElement> parents = schema.TryGetProperty("allOf", out var all) ? all.EnumerateArray() : [];

            // A property such as "type" may tell which extended form applies.
            if (Text(schema, "discriminator") is { } name && value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty(name, out var kind) && kind.ValueKind == JsonValueKind.String
                && schema.GetProperty("variants").TryGetProperty(kind.GetString()!, out var variant))
            {
                parents = parents.Append(variant);
            }

            return parents.SelectMany(parent => Flatten(parent, value, seen)).Prepend(schema);
        }

        private static IEnumerable<JsonProperty> Members(JsonElement schema, string name) =>
            schema.TryGetProperty(name, out var value) ? value.EnumerateObject() : [];

        private static string? Text(JsonElement schema, string name) =>
            schema.TryGetProperty(name, out var value) ? value.GetString() : null;
    }
}

/// <summary>Checks every response that the tests receive.</summary>
internal sealed class ContractHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        await response.Content.LoadIntoBufferAsync(cancellationToken);
        Contract.Check(
            request.Method.Method, request.RequestUri!.AbsolutePath, response,
            await response.Content.ReadAsByteArrayAsync(cancellationToken));
        return response;
    }
}
