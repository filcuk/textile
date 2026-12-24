using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Control;
using Textile.Fabric;

namespace Textile.Core;

/// <summary>Source-generated JSON metadata; every serialized type must be listed for AOT.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(PowerBiError))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(ClockResponse))]
[JsonSerializable(typeof(AdvanceClockRequest))]
[JsonSerializable(typeof(SeedDocument))]
[JsonSerializable(typeof(SeedResponse))]
[JsonSerializable(typeof(WorkspaceResponse))]
[JsonSerializable(typeof(WorkspaceList))]
[JsonSerializable(typeof(CreateWorkspaceRequest))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(ItemResponse))]
[JsonSerializable(typeof(ItemList))]
[JsonSerializable(typeof(CreateItemRequest))]
[JsonSerializable(typeof(UpdateDefinitionRequest))]
[JsonSerializable(typeof(DefinitionResponse))]
[JsonSerializable(typeof(OperationResponse))]
[JsonSerializable(typeof(EmptyResponse))]
[JsonSerializable(typeof(RunJobRequest))]
[JsonSerializable(typeof(JobResponse))]
[JsonSerializable(typeof(JobList))]
[JsonSerializable(typeof(QueryActivityRunsRequest))]
[JsonSerializable(typeof(ActivityRunResponse[]))]
public sealed partial class TextileJsonContext : JsonSerializerContext;
