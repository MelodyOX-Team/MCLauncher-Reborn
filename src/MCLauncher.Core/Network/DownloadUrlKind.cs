namespace MCLauncher.Core.Network;

// 镜像映射必须按类别分开做：库要走 /maven，资源对象要走 /assets，元数据走镜像根，一刀切换域名必然 404。
public enum DownloadUrlKind
{
    Metadata,
    Client,
    AssetIndex,
    Asset,
    Library,
    ModLoaderLibrary,
    ModLoaderInstaller,
    ModLoaderMetadata,
    ModPlatform,
    Custom,
}
