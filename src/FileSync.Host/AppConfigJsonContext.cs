using System.Text.Json.Serialization;

namespace FileSync.Host;

/// <summary>
/// <c>fsync.json</c> 的源生成上下文（HOST-M03）。
///
/// 为什么不能用反射序列化：daemon 是 Native AOT 产物，反射元数据会被裁掉，
/// 而失败发生在**运行时**（第一次读配置就崩），构建期一点提示都没有。
///
/// 读取放宽、写入收紧，是刻意的不对称：
/// * 读：允许注释与尾逗号、属性名不区分大小写 —— 这份文件是给人手写的；
/// * 写：固定缩进与 camelCase —— 这台机器写出去的东西要能被 diff 工具与另一台机器读懂。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(DeviceSection))]
[JsonSerializable(typeof(ServerSection))]
[JsonSerializable(typeof(IndexSection))]
[JsonSerializable(typeof(FolderSection))]
[JsonSerializable(typeof(FolderSection[]))]
[JsonSerializable(typeof(PeerSection))]
[JsonSerializable(typeof(PeerSection[]))]
[JsonSerializable(typeof(LimitSection))]
[JsonSerializable(typeof(PreviewSection))]
[JsonSerializable(typeof(VersioningSection))]
public partial class AppConfigJsonContext : JsonSerializerContext
{
}
