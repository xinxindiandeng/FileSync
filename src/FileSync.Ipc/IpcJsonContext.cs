using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSync.Ipc;

/// <summary>
/// System.Text.Json 源生成上下文。
/// 之所以必须用源生成：AOT 下反射式序列化会被裁剪，
/// 而且失败发生在运行时而不是构建期（docs/开发文档.md §19.4）。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(ErrorDto))]
[JsonSerializable(typeof(HelloRequestDto))]
[JsonSerializable(typeof(HelloResultDto))]
[JsonSerializable(typeof(StatusDto))]
[JsonSerializable(typeof(FolderDto[]))]
[JsonSerializable(typeof(FolderDto))]
[JsonSerializable(typeof(FolderDetailDto))]
[JsonSerializable(typeof(FailureDto[]))]
[JsonSerializable(typeof(FailureDto))]
[JsonSerializable(typeof(PageDto<FailureDto>))]
[JsonSerializable(typeof(PageDto<EventDto>))]
[JsonSerializable(typeof(ConflictSideDto))]
[JsonSerializable(typeof(ConflictDto[]))]
[JsonSerializable(typeof(ConflictDto))]
[JsonSerializable(typeof(ConflictExplainDto))]
[JsonSerializable(typeof(PeerDto[]))]
[JsonSerializable(typeof(PeerDto))]
[JsonSerializable(typeof(EventDto[]))]
[JsonSerializable(typeof(EventDto))]
[JsonSerializable(typeof(SettingsDto))]
[JsonSerializable(typeof(CommandResultDto))]
[JsonSerializable(typeof(SettingsUpdateResultDto))]
[JsonSerializable(typeof(DiagnosticsResultDto))]
[JsonSerializable(typeof(FolderRefDto))]
[JsonSerializable(typeof(FileItemDto))]
[JsonSerializable(typeof(FileItemDto[]))]
[JsonSerializable(typeof(FileListResultDto))]
[JsonSerializable(typeof(FileReadDto))]
[JsonSerializable(typeof(FilePreviewDto))]
[JsonSerializable(typeof(FileCompareDto))]
[JsonSerializable(typeof(RemoteDeviceRefDto))]
[JsonSerializable(typeof(RemoteReadDto))]
[JsonSerializable(typeof(RemoteTreeItemDto))]
[JsonSerializable(typeof(RemoteTreeItemDto[]))]
[JsonSerializable(typeof(RemoteTreeDto))]
[JsonSerializable(typeof(FolderAddDto))]
[JsonSerializable(typeof(ConflictResolveDto))]
[JsonSerializable(typeof(PeerAddDto))]
[JsonSerializable(typeof(PeerRemoveDto))]
[JsonSerializable(typeof(EventQueryDto))]
[JsonSerializable(typeof(SubscribeDto))]
[JsonSerializable(typeof(SettingsPatchDto))]
[JsonSerializable(typeof(PlanRequestDto))]
[JsonSerializable(typeof(PlanRowDto))]
[JsonSerializable(typeof(PlanRowDto[]))]
[JsonSerializable(typeof(SyncPlanDto))]
[JsonSerializable(typeof(AuthoritySetDto))]
[JsonSerializable(typeof(ShareSetDto))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
public partial class IpcJsonContext : JsonSerializerContext
{
}
