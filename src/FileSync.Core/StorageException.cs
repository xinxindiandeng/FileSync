namespace FileSync.Core;

/// <summary>
/// 持久化失败（索引、迁移、断点写入）的统一异常。放在 Core 是因为 Scanner 与 Storage
/// 都要用它，而 Scanner 不允许依赖 Storage（规范 §12 的"防止底层异常泄漏"要求不变）。
/// </summary>
public sealed class StorageException(string message, Exception? inner = null) : Exception(message, inner);
