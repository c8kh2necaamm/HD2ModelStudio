# HD2 Model Studio (`v0.3.12`)

独立、便携、免污染宿主机环境的《绝地潜兵 2》(Helldivers 2) 角色模型转换与原版 IAS 物理/模型 3D 浏览工作台。

本项目基于 [egoist74110/HD2ModManager](https://github.com/egoist74110/HD2ModManager) (`v1.1.17`) 的底层纯 C# 转换核心独立解耦构建，遵循 **GNU General Public License v3.0 (GPLv3)** 开源协议。

---

## v0.3.12 修复与升级

- **IAS Mod 页签新增「同步替换同套装头盔」**：复用普通 Mod 的 `SetId` / 名称 / 型号前缀匹配规则自动联动 `IAS 底子头盔`；若兼容列表里没有同套头盔则保留当前/默认头盔并显示提示。
- **IAS Mod 页签新增默认勾选的「批量导出自动轮换底子」开关**：勾选后批量导出按列表从上到下依次更换正式底子护甲与头盔（并在日志与结果列表中标出实际使用的底子）；取消勾选则固定使用当前选中的底子。
- **无名 `0x...` 内部占位护甲/头盔统一置底并自动跳过**：普通 Mod 与 IAS Mod 两边下拉列表均将无正式名称的 `0x...` / `Armor #...` 条目排到最末尾，批量 IAS 自动轮换时默认跳过它们。

---

## v0.3.11 修复与升级

- **IAS 3D 物理预览补齐「应用候选」「撤销应用」「恢复原始物理」**：支持将自动优化产出的候选物理配置安全写回当前打开的 IAS `.zip` 包；写回前自动在便携目录 `data\backups\` 保留上一步与最原始备份，校验后自动刷新当前预览，支持一键撤销或还原。
- **统一「模型编辑」与「装备挂点」窗口右键旋转方向**：修正 `IasEditorWindow` 与 `IasEquipmentManipulation` 的相机方向增减符号，使其上下左右旋转手感与主界面完全一致。

---

## v0.3.10 修复与升级

- **IAS 3D 物理/模型浏览新增自动调优工具栏**：补齐「自动优化」「优先补齐缺失骨链」与「另存候选包」（含「取消优化」按钮），支持左右视口对比「原版回放 vs 候选回放」，并将优化后的物理配置安全另存为新的 IAS `.zip` 包（校验后落盘，不改动原文件）。
- **普通 Mod 导出按钮上方新增导出文件名实时预览**：随「导出名称」、目标护甲与 ZIP/目录模式联动更新（如 `将导出：3452926700_DP-8.zip`），同时保持顶部共用「导出名称」输入框干净，不影响 IAS 导出命名。
- **精简眼球选项名并补齐悬停说明**：将「禁用眼球瞳孔放大 ($dilation)」改为「禁用眼球瞳孔放大」，并为它与「强制眼球材质不透明」添加详细的鼠标悬停 `ToolTip` 说明（适用场景与原理）。

---

## v0.3.9 修复与升级

- **彻底修复普通 HD2 Mod 导出「没有头」与「护甲部件残留」**：对齐原版 `HD2ModManager v1.1.17` 两阶段编译与重键流程，统一写入全局公共载体归档 `9ba626afa44a3aa3.patch_0`；按原版「最外层优先（Accessory → Armor → Undergarment）+ 其余未映射目标 Unit（含内层护甲与额外槽位，排除披风）生成 `CanonicalHiddenUnitBuilder(..., minifyCullingMeshes: true)` 极小隐藏空壳」执行双体型替换。
- **新增「头身合并」选项并精简普通 Mod 导出栏**：支持将头放入目标胸部最外层、身体放次外层并隐藏全部目标头盔（目标胸部仅单层时自动回退并提示）；移除多余的「替换指定护甲 / 头盔」复选框，目标选择器常开。
- **普通 Mod 导出文件名自动追加护甲型号**：例如 `DP-8“山峦鳞甲”` 自动导出为 `角色名_DP-8.zip`（无编号前缀时回退为清洗后的护甲名），单次与批量导出均生效。
- **修复多 PMX 模之屋 `.zip` 导出失败**：保留包内完整 `.pmx` 相对路径并在导出层兼容裸名称回查；批量导出遇到多 PMX 包时自动优先选用主模型并记日志。
- **批量队列与界面易用性增强**：
  - 批量「+ 扫描」支持多选文件夹，且支持直接拖入单个或多个文件夹自动扫描入队。
  - 「运行环境」窗口为 4 项便携依赖补全部署目录路径提示与「打开目录」按钮，并提示升级版本时可直接复制 `runtime\` 复用。
  - 左侧「源模型」页新增支持导入格式简明说明（含静态无骨骼 `.glb` 2.0 提示）。

---

## v0.3.8 修复与升级

- **修复普通模型导出 `The input string '0x...' was not in a correct format.`**：将 `GameDataWorkspace.cs` 传入 `VpkUnitIdentityOverride` 的 `UnitId` 改为不带 `0x` 前缀的 `NameHash.ToString("x16")`。
- **修复 3D 预览无贴图只显示灰模**：在 `Bc7Encoder.RelativeCandidates` 中补充便携路径 `runtime\tools\texconv.exe` 与 `runtime\ias\aqsdk\deps\texconv.exe`，让预览贴图直接调用便携 `texconv.exe` 解码 BC7/DDS 底色贴图。
- **浏览界面改为 1:1 原版 `IasPhysicsPreviewDialog`（物理与模型预览）**：移除原版潜兵盔甲对照，支持直接打开 IAS 2.0 单包（`*_Patch.zip`）或目录，完整保留分件切换、4 种测试动作（静止下垂 / 平移急停 / 转身急停 / 潜兵步行）、逐帧播放、峰值跳转，以及 **底色贴图、新增交线、绑定接缝、形变边、骨链、控制杆、碰撞体、物理权重** 全部可视化选项。
- **全界面精简描述性文字**：移除各面板冗余引导段与括号说明，保持界面紧凑干净。

---

## v0.3.4 修复与精简

- **修复普通模型导出 `无法读取归档 0x... 的 TOC 头部模板`**：与原版保持一致，将 `GameDataWorkspace.cs` 传给底层归档读取器的归档名统一改为不带 `0x` 前缀的 16 位小写十六进制（`ArchiveHash.ToString("x16")`）。
- **修复 IAS 导出 `输出路径已存在`**：移除 `IasModExportService.cs` 预先创建临时目录 `stageDir` 的代码，交由底层 `IasPackagingService` 自行创建。
- **精简 IAS 导出页签界面**：移除重复的环境检查提示框与按钮（统一使用右上角「依赖管理 (Python / IAS)」入口），主导出按钮更新为「导出当前模型 (IAS 2.0 单包)」。

---

## v0.3.3 修复与升级

- **直接产出最新 IAS 2.0 单包 (`<ModName>_Patch.zip`)**：
  - 便携依赖管理器（`PortableRuntimeManager`）在解压 `HD2-IAS_*_Offline_Update.zip` 内的 `release.zip` 时，以纯 ZIP 方式一并便携提取 `app/HD2综合护甲系统.dll` 与同级运行库（仍跳过任何 `.exe`/`.msi` 安装器，零宿主机污染）。
  - 导出 IAS Mod 时，自动先在临时工作区生成标准双包（供原版 IAS 3D 浏览器实时预览），再调用官方 `HD2综合护甲系统.dll` 的 `PatchConversion.Run` 将其封装为新版 IAS 2.0 单包（含 `Addon/*.patch_*`、`manifest.json`、`credits.json`），直接输出单个 `<ModName>_Patch.zip` 供 Mod 管理器一键安装。
  - 若旧版 `runtime/ias/` 尚未包含 `HD2综合护甲系统.dll`，会自动平滑回退导出双包并在日志与弹窗提示前往「依赖管理」重新下载 IAS Generator。
- **修复 IAS 3D 预览归档资产缺失报错 (`Asset ... was not found in archive`)**：
  - 对齐原版 `PreviewKit` 过滤规则（排除披风 `Cape`、统一单一身形变体），并在选择对照护甲/头盔前通过游戏归档 TOC 预校验每个 `Unit` 真实存在于目标归档内；若所选护甲无有效网格则自动回退到 IAS 自身底子归档或首个有效归档。

---

## v0.3.2 修复与增强

- **补齐 10 份内置 HD2 材质模板 (`HD2MaterialTemplates.*.material`)**：从原版工程补齐 `tools/ref/HD2SDK-CommunityEdition/materials/*.material`（`advanced`、`alphaclip`、`alphaclip+`、`armorlut`、`basic`、`basic+`、`basic+OLD`、`emissive`、`original`、`translucent`）并完整嵌入 `HD2SourceMigration.dll`，修复普通 Mod 与 IAS 转换时提示缺少材质模板的问题。
- **普通护甲同套装身体与头盔同步替换**：在「普通 HD2 Mod」面板新增默认勾选的 **同步替换同套装头盔**，选择目标护甲时自动按游戏套装 `SetId`（及型号前缀兜底）联动选中同套装头盔，取消勾选后仍支持自由混搭。

---

## v0.3.1 修复

- **修复 IAS Mod 导出缺少 `--body-archive` / `--helmet-archive` 导致打包失败**：在右侧「IAS Mod」面板新增 **IAS 底子护甲 / IAS 底子头盔** 选择器（自动读取兼容底子并关联中英文护甲名），同时在单模型与批量 IAS 导出底层加入自动兼容底子匹配兜底，免去手动指定报错。

---

## v0.3.0 核心变更（恢复原版 IAS 浏览器 & 停用普通源模型预览）

1. **停用普通源模型直接 3D 预览**
   - 移除对 `.vpk` / `.pmx` / `.fbx` 等异构源模型的直接 3D 预览，避免不同引擎材质管线（如 DOA 眼睛着色器）与临时骨架重定向导致的眼睛发白、手部弯曲等问题。
   - 打开或拖入普通源模型时仅轻量读取包内角色列表与原文件名，保持极速响应，可直接进行单模型或批量导出（普通 HD2 Mod / IAS Mod）。
2. **100% 恢复原版 HD2ModManager 的 IAS 成品模型浏览器 (`IasModelFitDialog`)**
   - 直接调用原版 `IasStandardConverter.ReadFitAsync`、`IasStandardConverter.ReadFitReferenceAsync` 与 `IasPreviewMaterials` 渲染管线，读取成品 IAS 的 `.patch_*` 网格、DDS 贴图、真实 `HD2IndependentRig` 骨架权重与游戏动作库。
   - 完整保留原版全部交互选项：
     - **底色贴图开关**（含半透明/镂空面片深度排序）
     - **双视口同步旋转/滚轮缩放** + **叠加对比 / 并排对比切换**
     - **原版潜兵对照** & **选普通 Mod（`.patch_*`）对照**
     - **HD2 动作预览**：`自然站立 (Stand)` / `行走 (Walk)` / `持枪 (Rifle)` / `绑定姿势 (Bind)` + 播放/暂停 + 时间轴拖动
     - **精确身高与肩宽厘米差值实时读数**
     - **整体倍率调节**（缩小 / 放大 / 一键推荐 / 还原 100%）与 **头部倍率**（跟随全局 / 0.5–2.0 独立调节）
   - 支持打开已解压的 IAS 目录（`main/` + `companion/HD2IndependentRig/`）、包含主包与配套包 `.zip` 的导出目录、直接拖入 IAS 目录/ZIP，或在右侧导出 IAS Mod 完成后一键载入中间浏览器预览。

---

## 历史版本亮点

### v0.2.1
- **IAS 自动下载纯便携二层解包（零宿主机污染）**：自动识别 `HD2-IAS_*_Offline_Update.zip` 内的套娃 `release.zip`，纯 ZIP 便携提取核心组件，全程不运行任何 `.exe` 安装器、不写系统注册表。

### v0.2.0
- **批量导入与批量导出**：支持文件多选、批量拖拽、扫描目录、顺序隔离执行、一键取消与“仅重试失败项”。
- **护甲双体型同步替换（健壮 Stocky + 瘦弱 Slim）**：选择目标护甲导出普通 Mod 时，自动为 `body=0` 与 `body=1` 两个体型生成各自对应的原版外壳替换文件。
- **全依赖一键自动下载（便携零污染）**：支持一键部署便携 Python 3.12、IAS Generator、AQSDK 与 `texconv.exe` 至程序目录 `runtime/` 下。
- **深色主题下拉框可读性修复 & 默认原文件名导出**。

---

## 支持的输入格式

- **待转换源模型**：`.vpk`（支持附属材质 VPK）、`.gma`、GMod 散装插件目录、`.pmx.zip`、`.fbx`、`.vrm`、`.unitypackage`、`.glb`、VRChat `.zip`
- **原版 IAS 3D 预览输入**：IAS 成品导出目录（含主包/配套包 `.zip` 或已解压的 `main/` + `companion/HD2IndependentRig/`）、单个 IAS 主包/配套包 `.zip`（自动配对同目录另一半）；对照普通 Mod 支持任意 `.patch_*` 文件。

---

## 目录结构与便携隔离

所有配置、缓存与按需下载的运行环境均隔离在程序所在目录内，不写入系统注册表、`PATH` 或 `%APPDATA%`：

```text
HD2ModelStudio/
├── HD2ModelStudio.exe
├── config/          # studio_settings.json（记住游戏目录与输出偏好）
├── runtime/         # 按需部署的便携依赖（仅导出 IAS 或按需转换时使用）
│   ├── python/      # Python 3.12 Embeddable（含 isolated pip 环境）
│   ├── ias/         # HD2-Integrated-Armor-System Generator（含 IAS 2.0 单包转换器）
│   ├── aqsdk/       # HD2SDK-AQ-Edition
│   └── tools/       # texconv.exe
└── exports/         # 默认导出目录
```

---

## 上游同步清单（跟随 `egoist74110/HD2ModManager` 更新）

本项目只引入了原项目 `v1.1.17` 的纯 C# 核心库与必需资源（统一放在 `vendor/HD2ModManager/` 下），未引入主程序 UI、Mod 管理器安装/部署逻辑及平台相关外壳。若后续上游发布新版本需要同步，只需覆盖以下路径：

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
- `vendor/HD2ModManager/HD2SourceMigration/IasPackaging/Bc7Encoder.cs` 中便携 `texconv.exe` 候选路径（`runtime\tools\texconv.exe`、`runtime\ias\aqsdk\deps\texconv.exe`）
- 同步完请检查并确认发布包 `HD2SourceMigration.dll` 内仍包含全部 **10 份** `HD2MaterialTemplates.*.material` 与 `HD2.EquipmentCatalog`

---

## 编译要求

- Windows 10/11 x64（运行需安装 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0)）
- 从源码编译：.NET 8 SDK

```bash
dotnet build HD2ModelStudio.sln -c Release
dotnet publish src/HD2ModelStudio.App/HD2ModelStudio.App.csproj -c Release -r win-x64 --self-contained false -o publish/HD2ModelStudio-v0.3.17-win-x64
```

## 开源许可

本项目遵循 [GNU General Public License v3.0](LICENSE.txt)。底层转换库源自 `egoist74110/HD2ModManager`，位于 `vendor/HD2ModManager/`。
