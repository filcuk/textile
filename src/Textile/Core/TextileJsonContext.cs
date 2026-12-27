using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Control;
using Textile.Fabric;
using Textile.PowerBi;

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
[JsonSerializable(typeof(FaultRequest))]
[JsonSerializable(typeof(FaultResponse))]
[JsonSerializable(typeof(FaultList))]
[JsonSerializable(typeof(LoggedRequestList))]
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
[JsonSerializable(typeof(ScheduleRequest))]
[JsonSerializable(typeof(ScheduleResponse))]
[JsonSerializable(typeof(ScheduleList))]
[JsonSerializable(typeof(QueryActivityRunsRequest))]
[JsonSerializable(typeof(ActivityRunResponse[]))]
[JsonSerializable(typeof(GroupResponse))]
[JsonSerializable(typeof(GroupList))]
[JsonSerializable(typeof(GroupRequest))]
[JsonSerializable(typeof(DatasetList))]
[JsonSerializable(typeof(ReportResponse))]
[JsonSerializable(typeof(ReportList))]
[JsonSerializable(typeof(ImportResponse))]
[JsonSerializable(typeof(ImportList))]
[JsonSerializable(typeof(Gen1DataflowList))]
[JsonSerializable(typeof(RefreshRequest))]
[JsonSerializable(typeof(RefreshList))]
[JsonSerializable(typeof(RefreshDetail))]
[JsonSerializable(typeof(EnhancedRefresh))]
public sealed partial class TextileJsonContext : JsonSerializerContext;
