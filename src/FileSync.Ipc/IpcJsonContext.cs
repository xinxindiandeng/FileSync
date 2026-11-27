using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSync.Ipc;

/// <summary>
/// System.Text.Json 源生成上下文。
/// 之所以必须用源生成：AOT 下反射式序列化会被裁剪，
/// 而且失败发生在运行时而不是构建期（docs/开发文档.md §19.4）。
///
/// 线路上只用 <see cref="Relaxed"/> 这一个实例：默认编码器把每个非 ASCII 字符写成
/// <c>\uXXXX</c>（中文 UTF-8 3 字节 → 6 字节），中文文本在帧里凭空翻倍 ——
/// 两个 256 KiB 中文文件的"比较"响应就够撞上 1 MiB 帧上限。NDJSON 的唯一消费者
/// 是自己的 UI/daemon，输出是 UTF-8 字节流不是 HTML，放宽转义没有注入面。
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
[JsonSerializable(typeof(PreviewPageRequestDto))]
[JsonSerializable(typeof(PreviewPageDto))]
[JsonSerializable(typeof(PreviewSeekRequestDto))]
[JsonSerializable(typeof(PreviewSeekDto))]
[JsonSerializable(typeof(FileCompareDto))]
[JsonSerializable(typeof(CompareHunksRequestDto))]
[JsonSerializable(typeof(DiffHunkDto))]
[JsonSerializable(typeof(DiffHunkDto[]))]
[JsonSerializable(typeof(FileHunksDto))]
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
    /// <summary>
    /// 线路统一实例。**运行时 options 必须镜像上方特性的全部设置**，再只改编码器 ——
    /// 只传 Encoder 时命名策略按裸 options 走（没有 snake_case），
    /// 收发两侧字段名对不上：状态帧里的 id 全变 null（SelfCheck 当场抓住）。
    /// </summary>
    public static readonly IpcJsonContext Relaxed = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
