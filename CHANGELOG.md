# Changelog

## v0.3.49
- **同步上游 `HD2ModManager v1.2.2` 到 `vendor/HD2ModManager/`**：新增 11 个底层文件（`IasHemClearance.cs`、`IasStance.cs`、`PatchExtractor.Stance.cs`、`ias_blink.py`、`ias_unit_identity.py`、`EncodedTextureCache.cs`、`OpacityEdgeFade.cs`、`BlenderLocator.cs`、`BlenderProject.cs`、`blend_export.py`、`kkbp_layers.py`），干净覆盖 27 个文件、三方合并 4 个文件；`Bc7Encoder.cs` 同时保留上游编码缓存与本地 POT 缩放，`IasPreviewPython.cs` 保留本地便携提示。
- **重做「依赖管理」弹窗（固定 4 列按钮轨道）并新增 Blender 5.3 / IAS Generator 目录选择**（`RuntimeDependenciesWindow.xaml` / `.xaml.cs`）：
  - 第 2 项 `IAS Generator` 新增 **`选择目录`**（支持选目标或上层目录自动定位），写入 `data\settings.json` 的 `CustomGeneratorDirectory`。
  - 第 4 项下新增 **`5. Blender 5.3（可选 · 仅导入 .blend）`**，提供 **`清除选择`**（仅清除手动路径，不删本机文件）、**`选择目录`**（支持选上层目录并硬校验 Blender `5.3`）与 **`打开目录`**，写入 `data\settings.json` 的 `CustomBlenderPath`。
  - 彻底便携化 `BlenderLocator.cs`：移除 `%LocalAppData%\HD2ModManager\blender.path` 缓存、Windows 注册表扫描与 `HD2_BLENDER` 环境变量读取，缓存改为 `<AppDir>\data\blender`；缺失 Blender 5.3 时提示前往「依赖管理」第 5 项选择。
- **统一单次扫描识别器 `InputClassifier.cs`**（`MainWindow.xaml.cs` / `MainWindow.PhysicsRegions.cs`）：优先直判 `.hd2modelstudio.json`，按前 8 字节 Magic Bytes 识别 `.zip` / `.rar` / `.7z`，精确校验 `*.patch_*`（排除 `.gpu_resources` / `.stream`），支持 `.rar` / `.7z` 内 IAS 包与半套主包/配套包提示，并放开 `.blend` 后缀；保留多 VPK/GMA 自动配对优势。
- **多角色合集包自动展开进批量队列**（`BatchExportService.cs` / `MainWindow.xaml.cs`）：`BatchJobItem` 新增 `ModelStem` 字段（去重键改为 `(SourcePath, ModelStem)`）；添加/扫描含多个角色入口的 GMod / VPK / PMX / VRChat 合集包时自动拆分为多条独立任务并带上角色名，批量导出时传入 `job.ModelStem`。

## v0.3.48
- **取消眼球选项持久化**（`StudioSettings.cs` / `MainWindow.xaml.cs`）：移除 `DisableEyeDilation`（禁用眼球瞳孔放大）与 `ForceOpaqueEyeMaterials`（强制眼球材质不透明）的 `settings.json` 字段、启动读取与导出保存写入，每次启动固定为未勾选。
- **同步 `lilToon` 调色面板适配**（`IasEditorWindow.cs`，对齐 `HD2ModManager v1.2.1`）：接入 `ToneScale.Relative` 相对显示与读写换算（默认原图显示为 `1.00`）、按 `AnimeTone.HasExposure(outfit)` 在 `lilToon` 模式下隐藏「自动曝光补偿」，并区分「lilToon 渲染」/「旧版动漫材质」标题与重置按钮文案。
- **共用压缩包缓存解压逻辑与清理旧临时目录**（`ExternalArchiveStaging.cs` / `IasModExportService.cs` / `MainWindow.PhysicsRegions.cs`）：抽出共用的指纹缓存解压、加锁与 Zip-Slip 越界校验，`IasModExportService` 改为复用 `EnsureZipExtractedDirectory`；`OnRegenerateRegionsClick` 在写入新 `tempOut` 前删除上一次的 `regionCandidateStageDir`。

## v0.3.47
- **更新文案与 `README.md`**（`MainWindow.xaml` / `MainWindow.PhysicsRegions.cs` / `README.md`）：
  - `高质量物理` 复选框文案与 ToolTip 去掉仅限 PMX 的旧说明，对齐 `HD2ModManager v1.2.1`（适用于 PMX 及无原生物理骨骼的 VRM / FBX / VRChat / GLB）。
  - 更新左栏「支持导入格式」说明并精简文案；修正「原始模型」错字。
  - 将 `README.md` 同步到 `HD2ModManager v1.2.1` 与最新功能/发布包现状。

## v0.3.46
- **同步上游 `HD2ModManager v1.2.1`**（`vendor/HD2ModManager/`，保留全部本地补丁）：12 个干净文件覆盖、3 个新增文件拷入、4 个本地补丁文件（`IasPackagingOptions.cs`、`IasPackagingService.cs`、`VpkExtractor.cs`、`AvatarPackage.cs`）0 冲突合并；无原生物理的 `VRM / GLB / FBX` 现可走 PMX 同款物理识别与生成，并自动过滤 VRChat / Unity 多模型包中的道具 FBX。
- **放开 `IsPmxSourceCandidate` 多格式圈选物理校验**（`MainWindow.PhysicsRegions.cs`）：支持 `.glb` / `.fbx` / `.vrm` / `.unitypackage`（及对应压缩包）在导出自动载入时关联圈选物理，同步更新文件选择框筛选器与提示文案。
- **修复左右对比预览左侧贴图缺失**（`MainWindow.PhysicsRegions.cs` / `MainWindow.xaml.cs`）：生成候选预览时同步保存原包 `regionBaselineTextures`，消除左侧「原来」视口回退为纯青色材质的问题。
- **修复左右对比切换测试动作不同步**（`MainWindow.PhysicsRegions.cs` / `MainWindow.xaml.cs`）：记录 `regionBaselinePart` 与 `regionBaselineMotionIndex`，在候选预览态切换动作时同步重算左侧原包 `regionBaselineClip`，并提取 `ClearRegionBaseline()` 统一清理基线状态。

## v0.3.45
- **修复左右对比渲染跨线程访问报错**（`MainWindow.xaml.cs`）：`DrawFrame` 内的 `RenderSide` 在 `Task.Run` 后台线程中改为复用 UI 线程预读的 `weights is not null`，不再直接读取 `ShowWeights.IsChecked`，消除「调用线程无法访问此对象，因为另一个线程拥有该对象。」。
- **收紧圈选物理源模型自动关联规则**（`MainWindow.xaml.cs` / `MainWindow.PhysicsRegions.cs`）：仅在导出/重建并自动载入预览时关联当前 `vm.CurrentSourcePath`；同包刷新、生成候选预览与放弃预览时保留已关联（或手动选择过）的 PMX；手动打开/拖入其他 IAS 包或历史记录时清空关联与对比基线，未关联时统一提示「生成预览时将提示选择原始 PMX」。

## v0.3.44
- **修复 `.rar` / `.7z` 拖入 PMX 源模型识别与重复弹框**（`MainWindow.PhysicsRegions.cs`）：`IsPmxSourceCandidate` 现先识别 `ExternalArchiveStaging.IsExternalArchive(path)` 并复用 `.done` 解包缓存检查 `.pmx`，消除误报「选区物理仅支持 PMX 源模型」与「生成预览」重复弹框选包；同时 `OnRegenerateRegionsClick` 兼容散装 `.pmx` 文件夹判空（`!Directory.Exists`）。
- **选区预览改为左右对比回放**（`MainWindow.PhysicsRegions.cs` / `MainWindow.xaml.cs`，对齐上游 `HD2ModManager v1.2.0`）：生成候选包后保留原包 `IasPhysicsScene` 作为 `baseline`，左侧视口实时播放 **`原来`**（开启圈选时追加 `· 在这里选区域`），右侧视口实时播放 **`调整后`**。
- **清理细节状态与临时目录**：`OnStageLostCapture` 中重置 `regionBoxDragging` 并调用 `ClearMarquee()`；`OnExportRegionCandidateClick` 导出成品后同步删除并清空 `regionCandidateStageDir`。

## v0.3.43
- **精简 Release 发布包体积（移除 `*.pdb`）**（`HD2ModelStudio.App.csproj`）：关闭 Release 调试符号输出并在 `Publish` 后自动清理 `libSkiaSharp.pdb`（约 97 MB）及各依赖的 `*.pdb` 调试符号文件，不影响任何运行功能。

## v0.3.42
- **精简导出元数据 `.hd2modelstudio.json`**（`SessionExportRecord.cs` / `IasModExportService.cs` / `MainWindow.PhysicsRegions.cs`）：移除写入 `sourceModelPath`（本机路径）与 `physicsRegions` 两个字段，同时删除不再使用的 `ReadPhysicsRecipeFromZip`。

## v0.3.41
- **`IasEnableLilToon` 默认关闭并标注「实验性」**（`MainViewModel.cs` / `MainWindow.xaml` / `MainWindow.xaml.cs`）：启动与打开模型时均不再默认勾选（移除自动开启逻辑），复选框文案更新为 `应用 lilToon 二次元渲染（实验性）` 并补充前置补丁与闪烁风险说明。
- **抽取共用 `BuildIasExportOptions(...)`**：合并常规导出、重建导出与圈选物理重生成 3 处重复的 `IasModExportOptions` 参数拼接（同时修复重建导出此前漏传 `FullPhysics` 与 `EnableLilToon` 的问题）。
- **精简 `StudioTheme.xaml` 样式模板**：`StudioModeRadioButton` 改为继承 `StudioToggleButton`（`BasedOn`），移除约 40 行重复模板定义。
- **清理 `regionCandidateStageDir` 冗余**：改为在「放弃预览」切回原包后顺手清理临时候选输出目录。

## v0.3.40
- **重做「圈选物理」与「循环」深色 UI**（`StudioTheme.xaml` / `MainWindow.xaml`）：新增 `StudioToggleButton` 与 `StudioModeRadioButton` 深色高亮样式，将默认白圆点 `RadioButton` 改为深色按钮组（`旋转 / 点选 / 框选`），统一整栏按钮与下拉框高度（`26px`）及间距，并为播放条 `循环` 按钮添加清晰的深色选中态。
- **修复「圈选物理」源模型校验**（`MainWindow.PhysicsRegions.cs`）：新增 `IsPmxSourceCandidate` 过滤掉 `.vpk`、`.gma`、`.glb`、`.fbx`、`.vrm` 等非 PMX 文件，避免误关联；当加载的源模型不是 PMX 时明确提示「选区物理仅支持 PMX 源模型」，并在已关联 PMX 时提示在左侧「绑定姿势」视口点选或框选。

## v0.3.39
- **修复 `lilToon` 渲染进游戏贴图闪烁**（`IasModExportService.cs`）：将 `ApplyAnimeRenderingAsync` 从 `PatchConversion.Run` **之前**移至 `FinalizeIasOutputAsync` 完成**之后**（与上游 `HD2ModManager v1.2.0` 的 `PrepareConvertedProductAsync` 对齐），直接对最终导出的单包 `.zip`（或回退双包时的主包 `.zip`）应用 `lilToon`，确保渲染前置补丁 `ee6b1ba7e22d71ed.patch_0` 与最终补丁同级保留，随后写入导出元数据。
- **按来源自动设置 `lilToon` 默认勾选 & 接入「普通 Mod 转 IAS」**（`MainWindow.xaml.cs` / `IasModExportService.cs`）：打开模型时，`PMX / VRM / GLB / FBX / VRChat / Unity` 自动勾选 `IasEnableLilToon`，`求生 VPK / GMod` 自动取消勾选（仍可手动修改）；`ConvertPatchModAsync` 同步接入 `EnableLilToon`。
- **新增 `global.json`**：将仓库默认 SDK 锁定到 `.NET 8`（`8.0.400` + `rollForward: latestFeature`），避免 GitHub Actions `windows-latest` 预装的 `.NET 10 SDK` 抢占默认编译器。
- **中栏 3D 预览新增「物理调整」功能**（`MainWindow.xaml` / `MainWindow.PhysicsRegions.cs` / `SessionExportRecord.cs`）：
  - 播放控制条新增 **`循环`** 开关，播完自动从头续播直到暂停。
  - 新增圈选物理栏：`旋转 / 点选 / 框选 / 清除选区`、物理类型（`裙子 / 头发 / 飘带 / 袖子 / 披风 / 挂件 / 去掉物理`）与软硬档位（`标准 / 更软 / 更硬`），支持 `加入修改 / 清空修改 / 生成预览`（调用原 PMX 与 `PhysicsRegions` 生成临时候选包试播，满意后点 `导出成品` 或 `放弃预览`）。
  - 导出元数据（`.hd2modelstudio.json`）新增 `sourceModelPath` 与 `physicsRegions`，重新打开成品包时可自动恢复配方继续调整。

## v0.3.38
- 同步上游 **`HD2ModManager v1.2.0`** 核心库（保留全部本地补丁：`IasOwnerSwitchEditor.cs`、`Bc7Encoder.cs` 非 2 次幂自动缩放、`SourceRetargetPipeline.cs` / `SourceMaterialSource.cs` 多 PMX `modelStem`、`IasPackagingOptions.cs` 头/虹膜缩放等 4 参数、`IasPreviewPython.cs` 便携路径、`physics_preview.py` F4 写回、`AvatarPackage.cs` .NET 10 兼容）。
  - 自动生效：MMD/PMX 转 IAS 自动为无物理裙子/头发/飘带/袖子补物理并试跑校准（默认轻量物理）、减少裙子里外层/垂带/腰饰穿模、手腕接缝修复（`WristSeam`）、新版调色默认亮度/饱和度 `1.00`。
- 新增「高质量物理（PMX，可能大幅掉帧）」开关（`FullPhysics`，默认关闭）。
- 新增「应用 lilToon 二次元渲染」开关（`EnableLilToon`，默认开启），导出时调用 `IasStandardConverter.ApplyAnimeRenderingAsync` 自动区分脸、皮肤、头发与衣服并应用 lilToon 光影与描边（遇到不支持材质时自动警告并保留原渲染）。随 `vendor/HD2ModManager/HD2SourceMigration/IasConversion/LilToon/` 保留 `LICENSE_AGPL-3.0.txt` 与 `LICENSE_lilToon.txt`。

## v0.3.37
- 调整「普通 Mod 转 IAS 2.0」导出命名后缀（`ExportNameFormatter.BuildPatchToIasName` / `IasModExportService.ConvertPatchModAsync`）：改为 `<原名>_P2IAS.zip`（不再追加 `_IAS`），避免与源模型直出的 `_IAS.zip` 混淆或重名覆盖。

## v0.3.36
- 新增「普通 Mod 转 IAS...」功能（`IasModExportService.ConvertPatchModAsync` / `MainWindow`）：支持将已有的普通 HD2 护甲/头盔补丁 Mod（`.zip` / `.rar` / `.7z` 或含 `*.patch_*` 的目录）转换为 IAS 2.0 单包（缺少官方转换器时自动回退双包），转换完成后自动加入已导出列表并加载 3D 预览。
- 复用现有依赖定位与封装流程：仅需便携 Python、`HD2SDK-AQ-Edition`、`IAS Generator` 与有效游戏 `data\` 目录，不依赖 `texconv.exe` 或 `L4D2` 目录。
- 在主窗口拖放中补充普通 HD2 补丁 Mod 识别（`LooksLikeOrdinaryPatchMod`），仅在非 IAS 包时弹窗询问是否转换，避免误判第三方 IAS 2.0 单包。

## v0.3.35
- 修复打开 `.rar` / `.7z` 压缩包时的格式显示与判断（`MainWindow.xaml.cs`）：按解压后的实际路径识别 `DescribeSourceFormat` 和 `isEmbedded`（散装 PMX 目录直接显示 `PMX`），并跳过无用的附属材质 VPK 检查。
- 完善 `ExternalArchiveStaging.cs` 边界处理：将 `.done` 缓存标记文件移至解压目录外（`extractRoot + ".done"`），避免混入暂存 `.zip`；补充解压条目路径防越界校验。
- 清理遗留源模型预览死代码：移除未调用的 `ModelImportSession.LoadPreviewAsync` 及其专属未引用辅助方法（净删 780+ 行，保留仍被参考模型使用的 `PreviewMeshPart` / `PreviewModelData`）。

## v0.3.34
- 支持直接拖入与导入 `.rar` / `.7z` 压缩包（`ExternalArchiveStaging`）：引入 MIT 协议纯托管库 `SharpCompress` `0.50.12`，按文件指纹自动解压到 `data\temp\archive_extract\`（退出软件时统一清理）；已接入主窗口拖放、源模型文件选择器（`SourceModelFileFilter`）、预览、普通/IAS 导出及批量目录扫描，并保留原包名用于导出命名（暂不支持加密压缩包）。

## v0.3.33
- 非 2 次幂贴图自动缩放为 2 次幂（`Bc7Encoder.EncodeToBc7`）：编码 BC7 前检查 DDS 头宽高（偏移 12 / 16），若非 2 次幂或 `< 4` 则向上取整到最近 2 次幂（`4 ~ 4096`）并通过 `texconv.exe -w <W> -h <H>` 一步完成缩放与编码，保持 0..1 UV 不偏移且零额外进程开销；已是 2 次幂的贴图保持原样。

## v0.3.32
- 新增「附属材质 VPK」自动识别（`SourceMaterialAutoDetector`）：打开 `.vpk` / `.gma` 时自动扫描同目录纯材质包（跳过数字分卷）并仅关联命中模型缺失材质的包。
- 支持多 VPK 拖放自动配对：一次拖入 1 个模型包 + 1 个或多个纯材质包时按包内内容区分（无视文件名与拖放顺序），自动打开模型包并填充「附属材质 VPK」，不再误进批量队列。
- 嵌入式模型（PMX/GLB/FBX/VRM/Unity）防误传：选中时自动清空残留 VPK，`IasModExportService` 增加 `!isEmbedded` 保护，避免触发 `IasPackagingService` 报错。
- 清理死代码与重复逻辑：删除未引用的 `IasDifferenceSwitchEditor.cs`、移除未引用的 `ListOwnerSwitchesAsync` 与 `list_difference_switches`，并新增 `JsonFileCache.cs` 统一缓存读写。

## v0.3.31
- 将底栏已导出记录区的勾选项文案由「保留各自底子」改为「保留原护甲/头盔」，与实际行为一致。

## v0.3.30
- 优化「模型编辑」窗口打开速度：移除打开时多余的第二次 Python 进程调用（`ListOwnerSwitchesAsync`），改为纯 C# 直接从 `outfit.Appearances` 按 `(domain, partId)` 去重提取 F4 开关（仅保存且有改动时调用 Python 写回 `.patch_*`）。
- 冷启动优化（Python 探测缓存）：`PortableRuntimeManager` 按 `python.exe` 路径、大小和修改时间缓存探测结果到 `data\cache\python_probe_cache.json`，冷启动未变更时直接秒读。
- 冷启动优化（护甲表本地化缓存）：`GameDataWorkspace` 按 `generated_customization_armor_sets.dl_bin` 指纹缓存本地化字符串表到 `data\cache\strings_*_cache.json`，跳过重复逐条读取游戏存档。

## v0.3.29
- 「F4 差分管理」改为直接读写 `.patch_*` 包体内的 `owner` Lua 清单（`IasOwnerSwitchEditor` + `physics_preview.py`）：不再依赖成品包中不存在的 `*.difference.ini`，与上方「F4 外观切换」下拉框同源。
- 支持对已导出及第三方 IAS 2.0 压缩包直接重命名或隐藏 F4 开关（隐藏时保留默认外观路由），通过 `PatchArchiveWriter` 写回 `.patch_*` 并执行字节级回读校验。

## v0.3.28
- 根治多 PMX 压缩包导出普通 Mod 报错：`SourceRetargetPipeline.cs` 在 `SourceAssetArchive.IsEmbeddedCharacterPath(vpkPath)` 为真时改用 `SourceAssetArchive.OpenEmbeddedCharacter(vpkPath, modelStem)`，一次修复 `OrdinaryModExportService.cs` 与 `ModelImportSession.cs`。
- 修复 `ModelImportSession.cs` 预览多 PMX 嵌入式压缩包时重复调用 `SourceMaterialSource.Open(sourcePaths)` 的问题：当 `archive is EmbeddedCharacterArchive` 时直接跳过。
- 将中间 3D 视口 `Stage` 背景色由 `#1E242E` 恢复为 `#142132`（与 `IasEquipmentWindow` 一致）。

## v0.3.27
- 修复 `IasEditorWindow.cs` 中 `IasDifferenceSwitchEditor` 误传 `LoadedIasPhysicsPackage` 而非 `package.SourcePath` 导致的编译错误。
- 修复普通 Mod 导出多 PMX 压缩包报错：在 `SourceMaterialSource.cs` 新增 `OpenEmbedded(string path, string? modelStem)`，`OrdinaryModExportService.cs` 读取嵌入式材质时传入 `effectiveStem`（使用最左栏选中的模型）。

## v0.3.26
- 系统窗口标题栏去掉版本号，固定显示 `HD2 Model Studio`。
- 顶栏灰色版本号改为自动读取程序集版本（移除 `MainWindow.xaml` 硬编码的 `v0.3.23`）。
- `PortableRuntimeManager.cs` 的 HTTP `User-Agent` 改为自动读取程序集版本（移除硬编码 `0.3.23`）。
- 「模型编辑」窗口（`IasEditorWindow`）新增可折叠「F4 差分管理」卡片（`IasDifferenceSwitchEditor`）：按实际 `*.difference.ini` 开关去重显示（不重复列 `形态 1`，改动同步生效两个体型），标注所属槽位（`护甲` / `头盔`），支持重命名、勾选保留/剔除及「预览」联动左侧 3D 视口；随「保存到当前包 / 另存为新 ZIP...」写回 `*.difference.ini`。

## v0.3.25
- 窗口标题改为自动读取程序集版本号（`typeof(MainWindow).Assembly.GetName().Version`），移除 `MainWindow.xaml` 中硬编码的版本号。
- `README.md` 标题移除版本号，保持为 `# HD2 Model Studio`。
- 中间 3D 预览视口底色由 `#142132` 调整为低饱和蓝灰 `#1E242E`，降低蓝偏并与暗色界面更协调。
- 便携导出目录支持自动跟随程序目录：默认 `data\exports\ordinary|ias` 在 `settings.json` 中存为 `null`；读取旧配置中指向其他目录的 `\data\exports\...` 时自动重映射到当前程序目录，避免改名或移动文件夹后仍指向旧路径。

## v0.3.24
- 统一导出命名函数（`ExportNameFormatter`）：集中管理普通与 IAS 的基础名清洗、护甲型号提取、`头身合并` 后缀（由 `_头身合并` 改为 `_merged`）及 IAS 短标识（`_IAS`，已带不重复），供导出服务与两边预览 4 处共用。
- IAS 导出页签新增与普通导出一致的实时导出名预览行（`将导出：<最终文件名>.zip`），位于导出按钮上方，随 Mod 名实时刷新。
- 支持散装 `.pmx` 文件与含 `.pmx` 目录导入（`PmxLooseSourceStaging`）：零新依赖，使用 .NET 自带 `ZipFile`（`NoCompression`）+ `PmxAssetArchive.ReadTextureReferences()` 自动暂存到 `PortablePaths.TempRoot\pmx_stage\`（按路径+修改时间+大小复用缓存，退出时统一清理）。
- 抽离 `MainWindow.xaml.cs` 重复的源模型文件选择框 `Filter` 常量并补上 `*.pmx`。
- 修复拖放 IAS 识别误判（如 `Krorina_IAS_Ready.zip`）：`IasPreviewService.LooksLikeIasZip` 取消纯文件名兜底，改为仅依据内容判定（`.hd2modelstudio.json`、`manifest.json`、`authored_manifest.json`、`*.patch_*`）；目录探测优先检查 `.hd2modelstudio.json`，排除含源模型的目录并限制递归深度。
- 打开目录 / 定位文件复用已有资源管理器窗口：通过 Windows 自带 `Shell.Application` 查找已打开相同目录的窗口，命中则直接置前（定位文件时调用 `SelectItem` 高亮选中），未命中再回退启动新窗口。

## v0.3.23
- 「普通 Mod」页签新增「共用部件」实时冲突提示：选中目标护甲/头盔时即时分析是否有其他原版护甲/头盔共用其 `Unit` 部件（排除披风），有冲突时显示警示与可展开明细。
- 勾选「头身合并」后，普通 Mod 导出文件名与实时预览（`将导出：...`）自动追加 `_头身合并` 后缀（单次与批量导出均生效）。

## v0.3.22
- 普通 Mod 导出生成隐藏空壳时改为传入真实 `avatar` 骨架变换信息（替代 `UnitTransformInfo.Empty`），对齐原版 `IasStandardConverter` 调用方式。

## v0.3.21
- 优化「运行环境」窗口 4 项依赖卡片文本：去除第 3、4 项状态行中重复拼接的完整路径，第 2–4 项状态统一为 `已就绪`。
- 明确标注各依赖适用范围：第 1–3 项标为 `仅 IAS 导出`，第 4 项 `texconv.exe` 标为 `普通 Mod 与 IAS 共用`。

## v0.3.20
- 冷启动优化：移除 `App.OnStartup` 中的同步 `CleanupTempDirectory()`，后置到窗口加载后的后台线程执行。
- `OnWindowLoaded` 中护甲表加载（`LoadGameDataCatalogAsync`）与运行环境检测（`RefreshRuntimeSummaryAsync`）改为并行执行，并合并冷启动时重复的 `RefreshIasBaseTargetsAsync()` 调用。

## v0.3.19
- 修复右侧 `ExportModeTabItem` 字体继承导致页签内容也变大加粗的问题，仅放大加粗页签标题。

## v0.3.18
- 右侧 `普通 Mod` / `IAS Mod` 切换栏改为全宽 50/50 大页签样式。
- `批量导出 (N)` 与 `重试失败 (N)` 按钮新增动态数量与无任务自动禁用状态；主导出按钮更名为 `导出单个普通 Mod` / `导出单个 IAS 2.0 Mod`。
- 清理 `MainViewModel` 死代码并精简左侧源模型提示与底部空状态文案。

## v0.3.17
- 抽取通用 `SearchableDropdown` 用户控件，替换 4 组重复联想搜索逻辑并统一 Unicode 横线归一化。
- IAS `.hd2modelstudio.json` 同步写入 `baseArmor` / `baseHelmet` 型号前缀；修复 `IasPreviewService` 备份目录建错的问题。
- 切换普通 Mod 或清空列表时同步重置预览状态；关闭程序时统一清理 `data\backups\` 下的临时备份。

## v0.3.16
- 统一普通 Mod 与 IAS Mod 下拉列表及底部「已导出」显示格式，IAS 底子护甲/头盔升级为实时联想搜索。
- 拦截底部列表中的普通 Mod 点击，避免误调 IAS 解析器报错；移除列表中的导出目录路径显示。
- `.hd2modelstudio.json` 的 `baseArmor` / `baseHelmet` 仅写入型号前缀；修复主窗口根标签缺失背景/前景色导致的标题发黑问题。

## v0.3.15
- 在标签后直接标注 `虹膜缩放比例` 与 `头部缩放比例` 的范围和默认值；移除中栏空状态重复按钮。
- 导出普通 Mod / IAS 单包 `.zip` 时在根目录写入 `.hd2modelstudio.json` 记录导出参数。

## v0.3.14
- 将「已导出 (N)」合并到中栏底部常驻折叠结果栏，新增勾选框、`全选 / 取消全选`、`重建勾选 (N)` 与「回填再编辑」/「定位」按钮。
- 批量队列状态标签前置；恢复原始物理后自动清理对应备份；移除遮挡预览顶部的导出横幅。

## v0.3.13
- 新增 `头部缩放比例`、`虹膜缩放比例` 与「贴图编码设备」（自动 / 可用 GPU / CPU）设置。
- 新增当前会话已导出 Mod 的回填再编辑与批量重建能力。

## v0.3.12
- **IAS Mod 页签新增「同步替换同套装头盔」**：复用普通 Mod 的 `SetId` / 名称 / 型号前缀匹配规则自动联动 `IAS 底子头盔`；若兼容列表里没有同套头盔则保留当前/默认头盔并显示提示。
- **IAS Mod 页签新增默认勾选的「批量导出自动轮换底子」开关**：勾选后批量导出按列表从上到下依次更换正式底子护甲与头盔（并在日志与结果列表中标出实际使用的底子）；取消勾选则固定使用当前选中的底子。
- **无名 `0x...` 内部占位护甲/头盔统一置底并自动跳过**：普通 Mod 与 IAS Mod 两边下拉列表均将无正式名称的 `0x...` / `Armor #...` 条目排到最末尾，批量 IAS 自动轮换时默认跳过它们。

## v0.3.11
- **IAS 3D 物理预览补齐「应用候选」「撤销应用」「恢复原始物理」**：支持将自动优化产出的候选物理配置安全写回当前打开的 IAS `.zip` 包；写回前自动在便携目录 `data\backups\` 保留上一步与最原始备份，校验后自动刷新当前预览，支持一键撤销或还原。
- **统一「模型编辑」与「装备挂点」窗口右键旋转方向**：修正 `IasEditorWindow` 与 `IasEquipmentManipulation` 的相机方向增减符号，使其上下左右旋转手感与主界面完全一致。

## v0.3.10
- **IAS 3D 物理/模型浏览新增自动调优工具栏**：补齐「自动优化」「优先补齐缺失骨链」与「另存候选包」（含「取消优化」按钮），支持左右视口对比「原版回放 vs 候选回放」，并将优化后的物理配置安全另存为新的 IAS `.zip` 包（校验后落盘，不改动原文件）。
- **普通 Mod 导出按钮上方新增导出文件名实时预览**：随「导出名称」、目标护甲与 ZIP/目录模式联动更新（如 `将导出：3452926700_DP-8.zip`）。
- **精简眼球选项名并补齐悬停说明**：将「禁用眼球瞳孔放大 ($dilation)」改为「禁用眼球瞳孔放大」，并为它与「强制眼球材质不透明」添加鼠标悬停 `ToolTip` 说明。

## v0.3.9
- **彻底修复普通 HD2 Mod 导出「没有头」与「护甲部件残留」**：对齐原版 `HD2ModManager v1.1.17` 两阶段编译与重键流程，统一写入全局公共载体归档 `9ba626afa44a3aa3.patch_0`。
- **新增「头身合并」选项并精简普通 Mod 导出栏**；普通 Mod 导出文件名自动追加护甲型号（如 `角色名_DP-8.zip`）。
- 修复多 PMX 模之屋 `.zip` 导出失败；批量「+ 扫描」支持多选文件夹和直接拖入文件夹扫描。

## v0.3.8
- 修复普通模型导出 `0x...` `UnitId` 格式报错与 3D 预览无贴图问题（补充便携 `texconv.exe` 候选路径）。
- 浏览界面改为 1:1 原版 `IasPhysicsPreviewDialog`（物理与模型预览）。

## v0.3.4
- 修复普通模型导出归档名带 `0x` 前缀报错与 IAS 导出 `输出路径已存在`。

## v0.3.3
- 直接产出最新 IAS 2.0 单包 (`<ModName>_Patch.zip`)，纯 ZIP 提取 `app/HD2综合护甲系统.dll` 与同级运行库。
- 修复 IAS 3D 预览归档资产缺失报错。

## v0.3.2
- 补齐 10 份内置 HD2 材质模板 (`HD2MaterialTemplates.*.material`) 并嵌入 `HD2SourceMigration.dll`。
- 普通护甲新增默认勾选的「同步替换同套装头盔」。

## v0.3.1
- 修复 IAS Mod 导出缺少 `--body-archive` / `--helmet-archive` 导致打包失败。

## v0.3.0
- 停用普通源模型直接 3D 预览，100% 恢复原版 HD2ModManager 的 IAS 成品模型浏览器。

## v0.2.1
- IAS 自动下载纯便携二层解包（零宿主机污染，纯 ZIP 提取，不运行任何 `.exe` 安装器）。

## v0.2.0
- 批量导入与批量导出、护甲双体型同步替换（健壮 Stocky + 瘦弱 Slim）、全依赖一键自动下载（便携零污染）。
