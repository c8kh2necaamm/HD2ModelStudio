# HD2 Model Studio (`v0.3.21`)

独立、便携、免污染宿主机环境的《绝地潜兵 2》(Helldivers 2) 角色模型转换与原版 IAS 物理/模型 3D 浏览工作台。

本项目基于 [egoist74110/HD2ModManager](https://github.com/egoist74110/HD2ModManager) (`v1.1.17`) 的底层纯 C# 转换核心独立解耦构建，遵循 **GNU General Public License v3.0 (GPLv3)** 开源协议。

版本更新记录见 [CHANGELOG.md](CHANGELOG.md) 或 GitHub **Releases** 页面。

## 主要功能

- **普通 HD2 Mod 导出**：对齐 `HD2ModManager v1.1.17` 两阶段编译与双体型替换（Stocky + Slim），支持同套装头盔联动、头身合并、头部/虹膜缩放与眼球兼容选项。
- **IAS 2.0 单包导出**：纯 ZIP 便携提取官方 `HD2综合护甲系统.dll` 与 `Worker.zip`（零安装器、零注册表），直接产出 `<ModName>_Patch.zip`，支持同套头盔联动与批量自动轮换底子。
- **IAS 3D 物理与模型预览**：内置 1:1 原版 `IasPhysicsPreviewDialog`，支持贴图/骨链/碰撞体/权重可视化、4 种动作回放、自动优化、应用候选/撤销与恢复原始物理。
- **批量队列与会话重建**：支持多选/拖入/扫描文件夹批量导出、失败项一键重试；底部常驻已导出列表支持勾选重建与回填再编辑，导出 `.zip` 根目录附带 `.hd2modelstudio.json` 记录参数。

## 支持的输入格式

- **待转换源模型**：`.vpk`（支持附属材质 VPK）、`.gma`、GMod 散装插件目录、`.pmx.zip`、`.fbx`、`.vrm`、`.unitypackage`、`.glb`、VRChat `.zip`
- **原版 IAS 3D 预览输入**：IAS 2.0 单包（`*_Patch.zip`）或目录、双包目录（`main/` + `companion/HD2IndependentRig/`）。

## 目录结构与便携隔离

所有配置、缓存与按需下载的运行环境均隔离在程序所在目录内，不写入系统注册表、`PATH` 或 `%APPDATA%`：

```text
HD2ModelStudio/
├── HD2ModelStudio.exe
├── data/            # settings.json、临时目录、回滚备份、默认导出目录
└── runtime/         # 按需部署的便携依赖（升级时可直接整体复制复用）
    ├── python/      # Python 3.12 Embeddable + numpy + lupa（仅 IAS 导出）
    ├── ias/
    │   ├── generator/   # IAS Generator 与 IAS 2.0 单包转换器（仅 IAS 导出）
    │   └── aqsdk/       # HD2SDK-AQ-Edition（仅 IAS 导出）
    └── tools/       # texconv.exe（普通 Mod 与 IAS 共用）
```

## 上游同步清单（跟随 `egoist74110/HD2ModManager` 更新）

本项目只引入了原项目 `v1.1.17` 的纯 C# 核心库与必需资源（统一放在 `vendor/HD2ModManager/` 下）。若后续上游发布新版本需要同步，只需覆盖以下路径：

| 类别 | 原项目路径（同步到 `vendor/HD2ModManager/` 对应位置） | 作用 / 关键注意点 |
| --- | --- | --- |
| 基础解密 | `Decryptor/` | 游戏归档解密与 `KeyProvider` |
| 装备数据 | `HD2GameItemAssets/` | 护甲/头盔/套装 ID、中英文名称与哈希字典 |
| 补丁重构 | `HD2ModAdaptation/` | TOC 扫描、`UnitMesh` 重建、隐藏空壳与归档写入 |
| 源模型读取 | `HD2SourceModel/` | `.vpk` / `.gma` / `.pmx` / `.fbx` / `.vrm` / `.glb` 等导入解析 |
| 迁移与物理核心 | `HD2SourceMigration/` | 含 `AutoPhysics/`、`IasConversion/`、`IasPackaging/`、`Retarget/`、`Segmentation/`、`VpkConversion/` 及根级骨架映射代码 |
| 关键嵌入资源（`HD2SourceMigration` 内） | `Retarget/body_pose_profile.json`、`Retarget/native_hand_surface.bin`、`Retarget/native_leg_surface.bin`、`Retarget/native_joint_skin.json`、`IasConversion/EquipmentCatalog.json`、`IasConversion/AnimeV3.gz`、`IasConversion/AnimeCel.dxbc` | 缺失会导致重映射、装备目录或材质编译异常；同步时核对 `HD2SourceMigration.csproj` 的 `<EmbeddedResource>` |
| 骨骼哈希表 | `HD2ModManager/Resources/AssetMetadata/bonehash.txt` | 骨骼名与哈希映射表 |
| 材质模板（10 份） | `tools/ref/HD2SDK-CommunityEdition/materials/*.material` | `advanced`、`alphaclip+`、`alphaclip`、`armorlut`、`basic+`、`basic+OLD`、`basic`、`emissive`、`original`、`translucent`（编译时嵌入 `HD2SourceMigration.dll`） |

**同步时不要覆盖 / 注意保留的本地改动：**
- `src/HD2ModelStudio.Core/` 与 `src/HD2ModelStudio.App/`（本项目独立 UI、便携路径、`.hd2modelstudio.json` 元数据、会话导出与备份清理逻辑）
- `vendor/HD2ModManager/HD2SourceMigration/VpkConversion/Bc7Encoder.cs` 中便携 `texconv.exe` 候选路径（`runtime\tools\texconv.exe`、`runtime\ias\aqsdk\deps\texconv.exe`）
- 同步完请检查并确认发布包 `HD2SourceMigration.dll` 内仍包含全部 **10 份** `HD2MaterialTemplates.*.material` 与 `HD2.EquipmentCatalog`

## 编译要求

- Windows 10/11 x64（运行需安装 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0)）
- 从源码编译：.NET 8 SDK

```bash
dotnet build HD2ModelStudio.sln -c Release
dotnet publish src/HD2ModelStudio.App/HD2ModelStudio.App.csproj -c Release -r win-x64 --no-self-contained -o publish/HD2ModelStudio-v0.3.21-win-x64
```

## 开源许可

本项目遵循 [GNU General Public License v3.0](LICENSE.txt)。底层转换库源自 `egoist74110/HD2ModManager`，位于 `vendor/HD2ModManager/`。
