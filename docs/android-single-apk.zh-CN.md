# JunimoGate 0.3.1 渠道兼容版 · 构建 245

> 以下为 V2 的历史构建记录。新增同步入口、App 模块改动和当前验证范围见 [WebDAV 同步](webdav.zh-CN.md)。

本次针对 Android 16、星露谷物语 1.6.15.3 和 JunimoGate 内置的 SMAPI 4.5.2.41。已复现并修复无分包时的快照异常。没有从好游快爆安装的游戏样本或连接的 Android 设备，尚未验证该渠道的证书、文件布局、许可回调和游戏启动结果。

## 异常证据

[Issue #5](https://github.com/leontismaro/JunimoGate/issues/5) 报告单 APK 首次准备失败，未提供实际字段值。Android 16 AOSP 的实现可以解释这条异常。

- [PackageImpl.getSplitNames()](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-16.0.0_r1/core/java/com/android/internal/pm/parsing/pkg/PackageImpl.java#L1384-L1386) 在没有分包时返回空数组。
- [PackageInfoUtils](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-16.0.0_r1/services/core/java/com/android/server/pm/parsing/PackageInfoUtils.java#L133) 直接赋值给 `PackageInfo.splitNames`，但[第 740 行](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-16.0.0_r1/services/core/java/com/android/server/pm/parsing/PackageInfoUtils.java#L739-L742) 将长度为零的分包路径转换为 `null`。
- 旧版 `ReadSources` 在两个字段同时为 `null` 时提前返回。只有一个为 `null` 时，无论另一侧长度是否为零，都抛出 `Split APK names and source paths are not aligned.`。这个异常发生在读取签名和打开游戏 ZIP 之前。
- 保留旧判断并把字段转换代码移到可在主机上运行的 `InstalledApkSources.Read` 后，回归测试出现同一异常。修复将两侧的 `null` 分别变为空列表。两侧数量都为零时只返回一个 base，其他情况必须等长、非空白且文件存在。名称和路径沿用同一索引，后续仍会拒绝重复名称、重复路径和错误的 base 身份。

日志标签为 `JunimoGate.Package`。例如 `apk-sources splitNames=0 splitSourceDirs=null` 代表 AOSP 的单包组合。这里是预期示例。日志只记录空值状态与计数，不打印安装路径和证书。

## 两个启动器的处理链

对照 [JunimoGate 029eafe](https://github.com/leontismaro/JunimoGate/tree/029eafed917ae853d6c0a59330ee273524168296) 和 [SMAPILoader c8e423e](https://github.com/keyarr/SMAPILoader/tree/c8e423e9c1b29b194083ff4eb40eb076e6223b8b)。SMAPI 子模块固定在 `9471959851a75dfa1f2648016b78fc171a5a1999`。

| 阶段 | SMAPILoader | JunimoGate |
| --- | --- | --- |
| 检测 | `ApkTool` 查询两个包名，`GameApkTool` 优先 Samsung，最低版本 1.6.15.3。 | 环境页查询两个包名。实际准备入口 `GameLaunchContracts` 要求 `com.chucklefish.stardewvalley`。读取 PackageManager 的签名、版本、安装文件和更新时间。 |
| 选择 APK | `PublicSourceDir` 作基础包。按名称寻找 ARM64 和 content 分包，找不到就用基础包。 | 从 `SourceDir` 和配对的分包建立快照。按名称稳定排序，`GameInstallationPreparationSession` 对每个文件打开和哈希一次，按 ZIP 内容判断角色。单个 base 可以同时提供 Content 和程序集。 |
| Content | `GameAssetManager.VerifyAssets` 复制 `assets/Content` 到应用外部文件目录，以 Harmony 接入 `TitleContainer.OpenStream`。 | `StrictContentExtractor` 对所有 Content 来源一起预检，限制路径、符号链接、冲突、数量、大小和压缩比。写入私有暂存区并登记散列，`SmapiContentBridge` 从已准备的文件索引打开资源。 |
| 程序集 | `GameAssemblyManager` 先读 base，无程序集再试 ARM64 来源。用 `AssemblyStoreExplorer` 处理 v1 和 v2，提取游戏和启动器程序集。 | `GameWorkspacePreparer` 优先选择 ARM64 AssemblyStore v2，支持 ELF 中的 payload，没有匹配的现代存储才选择 v1。支持 MZ 和 XALZ/LZ4，要求游戏与 MonoGame 程序集和 Content 齐备。原生库检查独立进行。 |
| 加载 | `GameCloner` 加载 MonoGame 并改写工作副本。`SMAPIActivity` 使用 `Assembly.LoadFrom` 和反射调用 SMAPI 入口。 | 保留源工作区，将经过语义检查的桥接改写放在独立目录。发布快照前复核安装标记。`:game` 进程的 `SmapiDefaultAssemblyLoader` 在默认加载上下文按索引解析游戏和 Mod。保留宿主、框架和程序集身份限制。 |

复现的故障位于快照入口。按文件名猜测分包或重复打开 base 会绕开现有角色判断，并且可能生成重复文件。仍要求规范的 `assets/Content/` 路径。ZIP 条目扫描对大小写和斜杠更宽松，严格提取器只接收规范前缀，路径中的反斜杠仍受限制。两个项目都未证明好游快爆具体版本使用其他路径。未放宽 ZIP 防护或增加对缺失分包的猜测。

## 身份校验和设备验收

[SMAPILoader 976cfda](https://github.com/keyarr/SMAPILoader/commit/976cfdaf2a55a39ca27e5463969eba8efef45987) 删除了要求恰好两个分包的条件，并允许从基础包读取资源。JunimoGate 另有一项证书策略。`EnvironmentFragment` 中的“无法验证此游戏安装”只对应 `InstalledGameStatus.Unrecognized`，由 `ProductInformationService` 在 `KnownGameCertificate.Verify` 返回 `Unrecognized` 时设置。读到版本号、构建号并出现该提示，说明系统提供了签名信息，但当前签名或轮换历史不符合测试证书规则。该提示无法区分不同证书和多个当前签名者。

默认源码构建继续使用原有 Play 证书和受信任的轮换记录。此次单独发布的渠道版在编译时启用 `JunimoGateChannel245=true`。只对系统已安装的 `com.chucklefish.stardewvalley`、版本 `1.6.15.3`、构建号 `245` 允许其他签名。状态明确记录为 `ChannelPublisherUnverified`，不填写已知证书匹配值。原始签名、签名轮换历史仍用于更新标记、缓存和准备前后的一致性检查。缺失签名、其他包名、其他版本和构建号不适用此例外。游戏许可回调、文件完整性检查与 SMAPI 保持原样。

**风险**　同包名同版本的重签名程序也可能通过此策略。请只使用来源可信的游戏安装包。包名和构建号不能证明其发行者，也无法证明它来自某个特定商店。

本包与官方启动器和首版单 APK 补丁的签名不同。换装前请先在原启动器导出存档、Mod 和配置并确认备份可读。卸载会清除应用私有数据。无需卸载原版游戏。建议依次核对以下项目。

1. 查看设备日志中 `JunimoGate.Package` 的两个计数和游戏识别结果。
2. 无 Mod 首次准备，核对 Content、ARM64 程序集、桥接检查和 SMAPI 版本，确认进入标题画面。
3. 再次启动确认可复用工作区，使用备份副本测试存档和 Mod。另用正常分包安装回测更新与修复流程。

## 构建和验证

在 Linux x64 使用项目本地工具链，另需 OpenSSL。原始仓库请先初始化子模块，随附源码压缩包已经包含子模块内容。

```bash
./build/bootstrap-android.sh
./build/test-host.sh
JunimoGateChannel245=true ./build/test-host.sh
./build/build-compat-apk.sh
```

由于缺少仅供编译的游戏 DLL，本次编译 `JunimoGate.Core` 和 `JunimoGate.Android` 的 Release 版本，复用经过 SHA-256 和签名校验的 [0.3.1 ARM64 发布包](https://github.com/leontismaro/JunimoGate/releases/tag/v0.3.1) 中的其他模块。脚本使用 .NET Android SDK 的 ARM64 ELF 模板封装 DLL，用 zipalign 做 16 KB 对齐，使用仅保存在本地工具链中的测试签名。全新环境会生成不同签名。完整源码构建仍使用[项目原有流程](build-environment.md)。

`.github/workflows/compat-arm64.yml` 支持推送、PR 和手动触发，检查增量构建范围，运行主机测试和打包验证，上传 APK、校验和、验证报告和对应源码。此工作流用于 0.3.1 的 Core 和 Android 边界改动。若要修改其他运行模块，应走完整应用构建。当前仅在本地校验了工作流语法和构建步骤。

- 默认与渠道模式各通过 260 项主机测试，Core 40、Extraction 61、Rewriter 12、Mods 142、RuntimeProbe 5。另通过 RuntimePack 自检和 462 项本地化资源检查。
- 合成单包包含压缩 ZIP、ARM64 v2 存储、未压缩和 XALZ 程序集、其他 ABI 和 Content。另一组将 Content、ARM64 存储分别放入两个非标准文件名的分包。两组均通过准备、字节比对和原生清单检查。签名输入为合成快照，未执行真实游戏代码。
- 成品经项目 APK 检查器、apksigner 和 zipalign 校验。除签名文件、Core 和 Android 两个模块，另有 1,813 项与上游解压后的字节一致。成品中的 SMAPI 保留 `junimogate-4.5.2.41`。使用成品中的 Core 和 Extraction 模块在主机上重跑 101 项测试，覆盖了不同签名渠道的合成单包与分包准备过程。
