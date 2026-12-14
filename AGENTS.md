# AGENTS.md — SnipasteOCR

仿 Snipaste 的截图 OCR / 标注小工具。.NET 10 WinForms + **NativeAOT**,发布为单个原生 exe(约 188 MB),
OCR 引擎与中文模型全部内嵌,**识别完全离线**;翻译是可选联网功能(默认关闭,只有点「翻译」才调用 DeepSeek API)。

用户文档见 [README.md](README.md)(功能、热键、模型档位、准确率实测数据)。本文件只写给改代码的 Agent。

---

## 仓库布局

```
src/                       产品代码 (唯一的出货工程, 也是唯一的 .slnx 成员)
  Program.cs               入口: 单实例 Mutex + 托盘 + 手动消息循环
  SnipCoordinator.cs       截图流程调度 (启动覆盖层 / 防止重复启动)
  SnipMode.cs              Ocr | Image
  SnipOverlayForm.cs       全屏覆盖层: 框选、遮罩、标注交互、结果合成
  SnipGeometry.cs          框选几何唯一来源: 逻辑选区 → 导出物理矩形 / 有效选区判据
  Annotations/             标注引擎 (见下)
  OcrService.cs            OCR 引擎封装 (懒加载 / 档位切换 / 独立线程推理)
  OcrModelProfile.cs       模型档位枚举 (单独成文件, 便于设置自检不链接 OCR 引擎)
  OcrResultForm.cs         结果窗口: 框叠加、字符级拖选、缩放联动
  OcrText.cs               结果后处理: 阅读顺序排序、段落/CSV/Markdown 导出 (纯函数)
  OcrTable.cs              表格网格中间模型 (CSV/Markdown 表格的唯一来源)
  AtomicFile.cs            原子写入 (同目录临时文件 + Move; 图片与字节)
  OcrBox.cs                检测框四角几何辅助 (5 处调用点共用)
  OcrSelection.cs          选词几何纯函数 (字符索引反解 / 多选阅读顺序名次)
  OcrGlyphLayout.cs        CTC 字符框布局 (真实字符边界/高亮; 缺失时回退权重)
  AppSettings.cs           配置持久化 + AOT 安全 JSON 源生成上下文
  HotKeyManager.cs         全局热键注册/重注册 (支持运行期换键)
  HotKeyForm.cs            热键设置对话框 (按键录制)
  TrayController.cs        Win32 托盘图标 + 菜单
  StartupRegistration.cs   开机自启 (写 HKCU 的 Run 键, 无管理员权限)
  SleepPreventer.cs        防休眠 (SetThreadExecutionState; 不移动鼠标)
  PinnedWindowBase.cs      贴图窗口基类 (置顶/不激活/标题栏拖拽/DPI 落尺寸/鼠标穿透)
  PinnedImageForm.cs       图片贴图 (滚轮缩放 / Ctrl+滚轮透明度 / 双击复位 / 右上角「×」或右键关闭)
  PinnedTextForm.cs        文字贴图 (GDI+ DrawString; 分层窗口上不能用 ClearType)
  PinnedColorForm.cs       颜色贴图 (双击复制 HEX)
  PinnedRegistry.cs        贴图登记表 (关闭全部 / 取消全部穿透的唯一出口)
  PinnedImageLayout.cs     贴图尺寸/缩放/透明度/锚点纯函数
  SnipSizeBadge.cs         框选实时尺寸徽标 (宽 × 高, 物理像素; 纯函数布局 + 自绘)
  SnipMagnifier.cs         放大镜/取色器纯逻辑 (面板定位/底图采样/颜色格式化)
  SnipMagnifierControl.cs  放大镜子控件 (显示层; 不参与 RenderResult)
  UiTheme.cs               界面配色唯一来源 (强调蓝/深色底; 改主题只改这里)
  DialogTheme.cs           设置对话框的深色外观 (与主界面同一套 token; 含深色标题栏)
  WindowChrome.cs          无边框窗口圆角 (Win11 原生 / Win10 Region 兜底; 贴图窗口不用, 走显式 DONOTROUND)
  OcrPan.cs                结果窗口高倍缩放的平移夹紧 (纯函数; 图片覆盖视口, 小图居中)
  OcrConfidence.cs         置信度展示规则 (低分阈值/百分比格式; 只提示不过滤)
  TranslateClient.cs       OpenAI 兼容翻译客户端 (默认 DeepSeek, 可指向本机; 请求/解析/错误映射; JSON 源生成)
  TranslateForm.cs         独立译文窗口 (只读/复制/Esc; 居中于 owner 所在屏; 与结果窗口解耦)
  TranslateSettingsForm.cs 翻译设置对话框 (Key/接口地址/模型/目标语言/离线包/同意状态)
  OfflineTranslationPack.cs 离线翻译包清单 (7 文件 × 2 方向, SHA256 固定) / ModelScope 下载 / 安装状态
  MarianTranslator.cs      OPUS-MT ONNX 推理 (spm↔vocab 桥、贪心解码、分句纯函数)
  LocalTranslation.cs      离线翻译入口 (方向判定/引擎缓存/启用后禁止回退云端)
  TranslationRouter.cs     UI/本机 API 共用的翻译路由 (离线/云端/隐私门唯一来源)
  LocalApiServer.cs        本机 API 服务 (TcpListener/鉴权/路由/限长/并发/生命周期)
  LocalApiHttp.cs          HTTP/1.1 子集解析 + Host/Token 校验 + 响应构造 (纯函数)
  LocalApiJson.cs          本机 API 的 DTO + 源生成 JSON 上下文
  LocalApiSettingsForm.cs  本机 API 设置对话框 (启用/端口/Token/云端授权/真实状态)
  OnnxNativeLoader.cs      单文件发布下解压并加载 onnxruntime.dll (嵌入资源 + DllImportResolver)
  TranslateBarLayout.cs    图片下方译文面板布局 (绘制/命中/状态栏避让的唯一来源; 纯函数)
  TranslateHoverButton.cs  悬停「译」按钮布局 (贴块/让开工具栏与译文面板/粘滞区的唯一来源; 纯函数)
  ProtectedKey.cs          API Key 的 DPAPI 加密/解密 (CryptProtectData)
  ClipboardText.cs         剪贴板文本写入唯一入口 (统一 CRLF)
  ClipboardImage.cs        剪贴板图片读取 + 异常分类 (Ok/NoImage/Busy/Failed; CLIPBRD_E_CANT_OPEN)
  AppLog.cs                最小崩溃日志 (last-error.log, 64KB 上限, 仅在未处理异常/启动失败时写)
  NativeMethods.cs         Win32 P/Invoke (消息/热键/窗口/菜单/托盘/输入模拟)
tests/AnnotationTests/     离线自检, 747 项(装了离线模型时 749 项) (几何/标注拖拽约束/标注选中与手柄/选区整体平移/马克笔与序号/命中/历史/渲染/工具栏/尺寸徽标/放大镜取色/贴图布局/多屏定位/缩放平移/置信度展示/设置迁移/编辑框/OCR 后处理/表格中间模型/选词几何/双击选词/CTC 字符框/翻译客户端/译文面板布局/悬停译按钮布局/本机 API(解析/鉴权/路由/环回集成)/剪贴板异常分类)
tests/InteractiveTests/    交互自检, 240 项 (真实窗口 + 真实按键 + Ctrl 约束绘制 + 马克笔/序号 + 标注选中/拖动/层级/选区手柄/整体平移 + 贴图缩放/穿透 + 重复上次识别 + 拖拽实时尺寸 + 多屏定位 + 工具栏 tooltip + 提示文案 + 状态栏省略号 + 托盘菜单文案 + 结果窗口单击复制 + 悬停「译」翻译 + 图片下方译文面板 + 双击选词/三击选行 + 放大镜/取色 + DPI 基准 + CTC 选词 + 拖出收尾 + 缩放平移 + 置信度可视化 + 绘制缓存失效 + IME + 翻译窗口与居中 + Ctrl+回车直接识别 + 延时截图 + 贴图 DPI + 本机 API 设置与真实环回调用 + 资源释放, 需要桌面会话)
tools/DriveTest/           端到端驱动实际 exe (真实鼠标键盘事件 + 抓屏取证 + 校验导出图)
```

`src/Annotations/`:

| 文件 | 职责 |
| --- | --- |
| `Annotation.cs` | 单条标注模型: 几何 / 命中测试 / 克隆 / 平移 / 序号编号 |
| `AnnotationTool.cs` | 工具枚举与展示元数据 |
| `AnnotationDrag.cs` | 拖拽 Ctrl 约束 (矩形/椭圆变正, 箭头吸附 8 方向; 预览与提交共用) |
| `AnnotationEngine.cs` | 渲染引擎 (八种工具 + 马赛克像素化 + 箭头几何 + 马克笔宽度/序号徽标几何) |
| `AnnotationHistory.cs` | 撤销/重做 (快照模型, 深度上限 100) |
| `AnnotationHit.cs` | 命中入口 (容差 + 自上而下找最上层) |
| `AnnotationOrder.cs` | 层级调整 (纯列表重排, 不克隆不入历史) |
| `AnnotationSelection.cs` | 选中装饰绘制 (虚线框 + 8 手柄; **只在覆盖层调用, 绝不进 Draw**) |
| `SelectionResize.cs` | 选区 8 手柄的命中与拖拽几何 (逻辑像素; 逻辑→物理仍走 `SnipGeometry.ExportRect`) |
| `AnnotationToolbar.cs` | 自绘工具栏 (图标全矢量); 颜色/线宽收在「样式」按钮后 |
| `AnnotationPalette.cs` | 可选颜色/线宽的唯一来源 (工具栏预览、样式弹层、断言共用) |
| `StylePopupForm.cs` | 颜色与线宽弹层 (不抢焦点的顶层窗口; 与工具栏同一份布局常量) |
| `TextEditorOverlay.cs` | 文字输入**接收**载体(不负责显示) |
| `UiFont.cs` | 界面字体探测与回退 |

> README「项目结构」一节写的是 `SnipasteOcr/` 前缀,与实际的 `src/` 不一致 —— **以本文件为准**。

---

## 构建与验证

需要 .NET 10 SDK。所有命令用 PowerShell 执行。

> **SDK 环境 (2026-11-27 实测)**: 仓库根的 `global.json` 钉在 SDK **11.0.100-rc.3** ——
> 本机已装的 10.0.100-rc.1 安装不完整 (缺 `Microsoft.Extensions.Logging.*` 系列,
> 钉到它时任何 dotnet 命令都崩 TypeInitializationException)。
> SDK 11 RC 下 AOT publish 会把文档 xml 列进发布清单 (publish.targets 的 `@(FinalDocFile)`),
> 而 AOT 构建不在 bin 下产出该 xml → 必现 **MSB3030**; 对策是 csproj 里的
> `PublishDocumentationFile=false` (CS1574/CS1587 构建期检查不受影响)。
> 装上 .NET 10 GA SDK 后把 global.json 版本改回 10.0.1xx 即可。
> `scripts/publish.ps1` 的前置检查已内置守门: dotnet CLI 崩溃的人话提示、
> global.json 缺失/漂移警告、以及 MSB3030 配置 (缺 `PublishDocumentationFile=false`) 的硬校验。

```powershell
# 调试运行
dotnet build src/SnipasteOcr.csproj -c Debug

# AOT 发布 (win-x64 单文件原生 exe) —— 构建验证必须走这一步
dotnet publish src/SnipasteOcr.csproj -c Release -r win-x64 --self-contained -p:PublishAot=true
# 产物: src/bin/Release/net10.0-windows/win-x64/publish/SnipasteOcr.exe
```

```powershell
# 离线自检 (装了离线模型时 749 项, 否则 747 项), 无需桌面会话 —— 改完必跑
dotnet run --project tests/AnnotationTests              # 期望输出「全部通过」, 退出码 0
dotnet run --project tests/AnnotationTests -- sample    # 额外输出八种标注样例图
# 交互自检 (240 项) —— 需要可用的桌面会话
dotnet run --project tests/InteractiveTests
# 端到端驱动实际 exe (可选)
dotnet run --project tools/DriveTest -- <SnipasteOcr.exe 完整路径>
```

**改动的验证门槛**:

- 纯逻辑 / 几何 / 渲染 → `AnnotationTests` 必须全绿。
- 任何涉及**焦点、键盘输入、可见性**的行为 → 必须跑 `InteractiveTests`。
  **反射直接调用控件方法会绕过真实的焦点链与绘制路径**,会掩盖 bug,不能替代真实窗口验证。
- 影响 AOT 裁剪或模型资源的改动 → 必须真跑一次 `publish` 并运行产物,**不能只看 `build` 通过**。

### 打包 (`scripts/publish.ps1`)

- **默认会把离线翻译模型一起打进包**: 母本在仓库根 `models\translate\`(约 330 MB, 已在 `.gitignore`),
  脚本发布后复制到 `publish\models\` 再进 zip (产物约 350 MB)。纯 exe 分发用 `-NoModels`。
- **母本不要放 `src\bin\...`**: 脚本每次清理都会删 `bin`, 放那里等于每次打包都要重下 330 MB。
  仓库根没有时脚本会回退读 `%LOCALAPPDATA%\SnipasteOCR\models\`。
- 脚本自身含中文, **必须保持 UTF-8 BOM**; 改动后用 `powershell -File` 真跑一次,
  不要只靠编辑器/静态检查 (PS 5.1 按 ANSI 读取无 BOM 文件会直接语法错误)。

### AOT 发布环境 (只装 .NET SDK 不够)

`dotnet publish -p:PublishAot=true` 需要 **MSVC 链接器 + Windows SDK**。安装与验证:

1. 打开 `C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe`。
2. 修改已安装的 Visual Studio 实例(本机为 `G:\Program\Microsoft Visual Studio\18\Community`);
   列表为空时安装 **Visual Studio Build Tools** 即可,不必装完整 IDE。
3. 工作负载 → 勾选 **「使用 C++ 的桌面开发」**(Desktop development with C++),
   右侧确认包含 **MSVC x64/x86 生成工具** 与 **Windows 10/11 SDK** → 安装/修改。
4. 验证(必须返回非空路径,且 `vcvarsall.bat` 存在):
   ```powershell
   & "C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe" `
       -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
       -property installationPath
   Test-Path "<VS 安装路径>\VC\Auxiliary\Build\vcvarsall.bat"
   ```
5. **`where link.exe` 能找到 link.exe 不代表环境可用**:本机实测有
   `G:\...\VC\Tools\MSVC\14.50.35717\bin\Hostx64\x64\link.exe`,但同一实例缺
   `vcvarsall.bat`、x64 库与 Windows SDK,ILC 的 `findvcvarsall.bat` 仍报
   `Platform linker not found`。ILC 10.0.7 的判定链是
   `vswhere -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64`
   → `<VS>\VC\Auxiliary\Build\vcvarsall.bat` → `LIB`/`where link`。
6. 环境不满足时**不得把任务标记为发布验证通过**:在交付说明里写
   "AOT publish 未验证 (缺 C++ 工作负载)"并附上待复跑命令,不能用 `dotnet build` 代替。
   新版本 VS 若仍不提供 `vcvarsall.bat`(本机 VS 18 的 `vcvars64.bat` 只是转调它的壳),
   安装 VS 2022 Build Tools 的 v143 工具集或升级 ILC;**不要手改 VS 安装目录**。

---

## 代码优化(分三轮,每轮交报告)

用户要求"优化 / 重构"时**分三轮串行做**:① 清理冗余(死代码 / 重复逻辑 / 调试输出 / 过期注释)
② 结构优化(拆长函数 / 提公共逻辑 / 统一命名与返回值)③ 规范对齐(格式 / 日志 / 异常 / 接口 / 文档)。
顺序不能换,格式化放最后,**一轮一提交**,真 bug 单独修。每轮必交报告:改了什么(带 `file:line`) /
为什么改 / **可能带来什么风险**(触发条件 + 影响面 + 缓解)/ 验证证据 / 回滚方式,写完等确认再下一轮。
细则与禁区见 `docs/code-optimization-plan-20261204.md`。

---

## 硬性约束(踩过坑,别重犯)

### NativeAOT / 裁剪

- **JSON 必须源生成**:配置走 `SettingsJsonContext`(`JsonSerializerContext`)。直接用反射式
  `JsonSerializer` 会在裁剪后运行时失败 —— 这是 NativeAOT 最常见的坑。新增设置字段必须给默认值,
  旧配置文件反序列化后仍要可用。
- **模型程序集必须全部保留**:`TrimmerRootAssembly` 里 Medium 与 Tiny **两个**都要写,
  少一个则运行时切换档位找不到嵌入资源。改 `csproj` 后要真的跑一遍发布验证切换。
- **`IlcInstructionSet=avx2` 不能改**:SimdPaddleOCR 官方要求,x64 AOT 不指定会裁掉 SIMD 内核,
  速度差一个数量级。
- **不用字体画图标**:工具栏图标一律**矢量绘制**。踩过的坑:原先用 `↶`/`↷`(U+21B6/U+21B7)
  配 `Segoe UI Symbol`,该字体在目标机器不存在且这两个码位在本机 229 个字体族中都没有字形,
  渲染出 **0 像素**、按钮空白且无任何报错。

### 字体

- 所有字体经 `UiFont.Create(...)` 创建,不要直接 `new Font("Microsoft YaHei UI", ...)` ——
  字体缺失时 WinForms 会**静默回退**到 Microsoft Sans Serif,中文显示不出来还不报错。
  新增字体名要加进 `UiFont` 的候选列表。

### 单一来源(本项目的核心不变量)

同一份逻辑写两遍,就会在容差/阈值漂移后出现"预览与导出不一致""列表与表格不一致"。以下几何与规则
**必须复用,不得各自实现一份**:

| 唯一来源 | 覆盖的调用点 |
| --- | --- |
| `OcrTableBuilder.ClusterRows`(内部共用) | 阅读顺序排序 **和** 表格网格 **和** 段落/Markdown 导出的分行 |
| `OcrTableBuilder.Build` | 表格网格 → CSV **和** Markdown 表格 (两种格式不得各自重算分行分列) |
| `AnnotationHit.Tolerance` | 点选 **和** 拖动 **和** 悬停光标命中判定 (容差不得各取常数) |
| `SelectionResize` | 选区 8 手柄的命中 **和** 拖拽几何 (纯逻辑像素; 导出换算仍只走 `SnipGeometry.ExportRect`) |
| `SnipGeometry.MoveSelection` | 框内拖动整体平移 **和** 方向键微调 **和** 离线断言 (四边夹紧/尺寸不变) |
| `PinnedImageLayout` | 贴图初始尺寸 **和** 滚轮缩放 **和** DPI 变化 **和** 缩放锚点 (同一套换算) |
| `OcrText.BuildParagraphs`(私有,内部共用) | `ToPlainText` **和** `ToMarkdown` 的段落构造与行内接续 |
| `OcrBox`(`Corners`/`TopEdge`/`BottomEdge`/`AxisAligned`/`Contains`) | 画框、命中测试、字符范围高亮、包围盒、轴对齐 |
| `AnnotationEngine.ArrowGeometry.TryCreate` | 标注箭头 **和** 工具栏箭头图标 |
| `AnnotationEngine.OutlineColorFor` | 文字标注描边 **和** 正在输入的编辑框描边 |
| `AnnotationEngine.Draw` | 覆盖层实时预览 **和** 最终合成导出 |
| `AnnotationToolbar.ComputeLayout`(私有,内部共用) | 工具栏绘制 **和** 宽度测量(`MeasurePreferredWidth`) |
| `SnipGeometry.ExportRect` | 实时尺寸徽标 **和** `RenderResult` 裁剪导出 **和** 无效选区兜底 **和** 结果窗口的屏幕锚点 **和** 重复上次识别的区域记录 |
| `SnipGeometry.PickScreen` / `ToolbarLocation` | 覆盖层工具栏定位 **和** 多屏离线断言(夹紧边界必须是选区所在屏, 不是虚拟屏) |
| `UiTheme` | 覆盖层/标注工具栏/尺寸徽标/放大镜/结果窗口/菜单的强调色、深色底与弱化文本颜色(只收拢相同 ARGB, 不合并相近色) |
| `AnnotationDrag.ConstrainEnd` | 标注拖拽实时预览 **和** 松手提交 (否则松手瞬间形状跳变) |
| `AnnotationEngine.MarkerWidth` / `MarkerColor` | 马克笔渲染 **和** 工具栏线宽预览 (粗细/透明度必须同一套规则) |
| `AnnotationEngine.StepBadgeBounds` | 序号渲染 **和** `Annotation.Bounds` **和** 命中测试 (徽标半径随位数扩张) |
| `OcrPan` | 结果窗口平移偏移夹紧 **和** 离线断言; 缩放锚点反推也用它夹紧, 手写第二份范围公式会拖出背景空白 |
| `OcrConfidence` | 低置信度框标橙 **和** 悬停状态栏百分比; 阈值/格式化只写一份 |
| `SnipGeometry.MinDragSide` / `IsValidSelection` | 拖拽/松手判定 **和** 遮罩绘制 **和** 导出判据 |
| `SnipSizeBadge.Segments`(私有,内部共用) | 徽标文本度量 **和** 分段绘制 |
| `OcrSelection.CharIndexFromU` | 字符级拖选的光标索引 **和** 离线断言(唯一的中线判定实现) |
| `OcrSelection.BuildReadingRanks` | 多选/全选复制顺序 **和** 离线断言(内部复用 `OcrText.SortReadingOrder`) |
| `OcrGlyphLayout` | 结果窗口字符命中/高亮 **和** 离线断言; 不可用时统一回退 `OcrSelection.CharIndexFromU` + `_lineCumW` |
| `SnipMagnifier.ComputeLayout` | 放大镜定位 **和** 离线断言(贴边翻转/夹紧/不盖住光标) |
| `SnipMagnifier.Sample` / `FormatHex` / `FormatRgb` | 放大镜显示 **和** `C` 键剪贴板 **和** 离线断言 |
| `ClipboardText.Normalize` | 结果窗口复制 **和** 译文窗口复制 (统一 Windows CRLF, 避免不同入口换行不一致) |
| `TranslationBarLayout.Compute` | 译文面板绘制 **和** 鼠标命中/关闭图标 **和** 状态栏避让 (三处不得各算一份矩形) |
| `TranslateHoverButton.Compute` | 悬停「译」按钮绘制 **和** 点击命中 **和** hover 粘滞判定 (三处不得各算一份矩形) |

- `OcrBox.TopEdge` 与 `BottomEdge` 的取点顺序必须**同向**(`X1→X2` 与 `X4→X3`),
  否则按同一参数 `u` 插值出的高亮四边形会自交。
- `ArrowGeometry.TryCreate` 在起止点重合(`len < 1px`)时**返回 null 而非放行 NaN**,
  调用方必须判空 —— 否则 GDI+ 会静默画出垃圾或抛异常。
- **工具栏布局只有 `ComputeLayout` 一份**:`OnPaint` 与 `MeasurePreferredWidth` 都从它取坐标。
  踩过的坑:两边曾各写一套 `x += ...` 累加公式,结果宽度与实际布局不符 ——
  尾部凭空多出 27px 空白,收紧公式后又反过来溢出 2px。**新增按钮必须同时改 `ComputeLayout`**,
  且 `ToolbarCheck` 有断言守着"尾部留白 == 7px"与"宽度 ≥ 取消按钮右边界"。
- 结果窗口的导出按钮(`复制段落`/`复制 MD`)必须走 `OcrText.ToPlainText`/`ToMarkdown`,
  二者共用 `BuildParagraphs`;若各写一份行内接续规则,同一屏文字用两种格式导出会得到不同断句。
- **尺寸徽标报的数必须来自 `ExportRect`**:早期实现各写一份 `round(宽 × 缩放)`,且只在纵向判断了
  "上方放不下就塞进选区",横向没夹紧 —— 贴着屏幕右边框选时标签右半截被屏幕裁掉。
  现在布局统一由 `SnipSizeBadge.ComputeLayout` 夹紧四边(底部不放 —— 那里是工具栏),
  `SnipSizeCheck` 断言"任何选区位置下徽标都完整落在客户区内"。
- **徽标还要避开工具栏**:`PositionToolbar` 在选区贴底时会把工具栏翻转到选区上方,而工具栏是子控件,
  会整块盖住窗体自绘内容 —— 早期徽标正好落在同一位置,只剩 2px 可见。因此 `OnPaint` 必须把
  `_toolbar.Bounds` 传给 `ComputeLayout`,重叠时依次让到工具栏上方 → 选区内侧 → 工具栏下方。
- **放大镜/取色器必须共用 `_screen` 与 `SnipMagnifier`**:取色读取覆盖层启动时抓取的底图,
  **不能**在覆盖层显示后重新 `CopyFromScreen` —— 那时屏幕上已有遮罩/放大镜,会把界面自己取进去。
  放大镜是覆盖层子控件,只负责显示,不得画进 `_screen`/`RenderResult`;定位只走
  `SnipMagnifier.ComputeLayout`(夹紧到光标所在屏并避开光标),否则贴边时会盖住光标或越界。
- **放大镜子控件必须对鼠标返回 `HTTRANSPARENT`**:否则光标一旦落到它上面,框选/取色事件就被
  子控件吞掉,表现为鼠标卡住。框选完成、画标注、文字编辑时必须隐藏放大镜;它和底部提示条
  都只是覆盖层 UI,不参与导出。
- **字符光标索引必须允许等于文本长度**:`OcrSelection.CharIndexFromU` 返回 `0..n`(`n` = 行尾光标),
  按字符中线判定左右半格。踩过的坑:旧实现循环只推到 `n-1`,拖到行尾永远少选最后一个字符,
  且 `cur == t.Length` 的贴边收尾分支成了死代码。拖选复制与高亮共用 `_partial`,修一处两者同步修好。
- **清空选中只能走 `ClearSelection`**:`_selected`(整行)与 `_partial`(行内范围)必须同清。
  只清其一会留下"画面上没有高亮、`Ctrl+C` 却还能复制"的隐藏选区;Shift 取消最后一行时也要清掉
  指向已取消行的 `_partial`。`HasSelection` 只认 `_selected`,因为 `_partial` 必然伴随它。
- **多选复制的顺序必须按阅读顺序名次**:`GetSelectedText` 不能再按 `_lines` 检测顺序排序。
  检测顺序在多栏截图里可能右栏在前,直接按索引拼接会与「复制全部」不一致。
  名次由 `OcrSelection.BuildReadingRanks` 复用 `OcrText.SortReadingOrder` 生成,排序规则不得另写一份。
- **单击复制只在"未拖动的单击检测块"生效**:拖选(`_charDragMoved`)、`Shift` 多选(不进 `_charDrag`)、
  空白单击都不写剪贴板;复制范围就是当前检测块,不要合并同一视觉行(表格会粘列)。
  `OnMouseUp` 里复制后**不要**再调 `UpdateIdleStatus`,否则「已复制 N 字符」会立刻被「已选 N 字符」覆盖。
- **`OcrService.StatusChanged` 必须退订**:结果窗口用具名方法订阅,`OnFormClosed` 里 `-=`。
  匿名 lambda 无法退订,每开一次窗口就会在单例事件链上留下一个捕获 `this` 的委托,窗体无法回收。
- **CTC 字符框能用就不要再按权重猜**:`OcrService` 已开 `returnCtcAlignment: true`,
  `OcrGlyphLayout` 把 `EstimateCharacterBoxes()` 的逐 token 框展开为每个 UTF-16 字符的框。
  必须知道的语义:① 每个 token 一个框, token 可能包含多个字符 —— 边界按字符数均分, 框共享;
  ② 空格是一个独立 token(文本为 `" "`), 不能过滤; ③ 180° 旋转与竖排裁剪的坐标已由引擎还原,
  **不要再手动翻转字符框**, 只翻转归一化位置 `u`; ④ 竖排/长条检测框的字符框沿长边排列,
  当前不支持, 直接返回 null 回退; ⑤ CTC 缺失、字符数不一致、几何异常都必须回退到
  `_lineCumW` 权重 —— 宁可精度差一点, 不能让整行选词失效。
- **表格分列不能用单一左边界**:同一列里居中表头与右对齐数字的 `Left` 差别很大。
  `OcrText.BuildColumnBands` 取「单元格数最多的行」做参考(跨列表头只占一格, 不能让它桥接列间空白),
  把单元格 `[Left, Right]` 投影到 x 轴, 按空隙两侧单元格数量 + 空隙宽度选列分隔,
  再按最大重叠归入列带。分行仍只走 `ClusterRows`; 改分列时不要重新引入左边界容差聚类。

### 截图流程 / 标注

- **F3 直接识别复用确认入口**: 标注工具栏宽度有 650px 上限 (`ToolbarCheck` 守着), 不要再加文字按钮。
  `Ctrl+回车` / `Ctrl+点击「确认」` = 把标注后的图直接送 OCR, 普通回车/点击仍复制到剪贴板;
  两条路径共用 `ConfirmCore(toOcr)`。
- **工具栏宽度是"预算", 不是"上限越紧越好"**: 当前 32px 按钮 / 4px 间距 / 8px 分组,
  8 个工具 + 样式 + 撤销组 + 3 个文字按钮 = **632px** (上限 650)。这份空间是靠把颜色与线宽
  收进「样式」弹层 (106px → 32px) 换来的, 不要再靠缩按钮/缩间距去塞新东西;
  真要加常驻控件, 先做分组或溢出菜单。
- **无边框窗口的圆角只有 `WindowChrome` 一处**: Win11 走 DWM (`DWMWA_WINDOW_CORNER_PREFERENCE`),
  Win10 没有该能力, 退回 `Form.Region` 硬裁剪 (8px, 边缘是 1px 台阶)。Region 必须在
  **尺寸/DPI 变化时重建并释放旧对象**; 只对 `FormBorderStyle.None` 生效 (带边框窗口硬裁会把边框线切掉)。
  **贴图窗口不要用**: 它展示的是截图原像素, 圆角会把图片四角裁掉。`PinnedWindowBase`
  必须显式调 `Dwmapi.TrySquareCorners` (`DWMWCP_DONOTROUND`), 不要改成 `TryRoundCorners`
  或 `WindowChrome.Attach` (Win11 会因此裁掉四角像素与 1px 边框)。
- **样式弹层的关闭必须成套**: 绘制选中态看 `StylePopupOpen`; Esc 由覆盖层先关它
  (否则一次 Esc 会把整个截图关掉); 点到别处由覆盖层 `OnMouseDown` 关; 工具栏其它动作
  与 `SetTool` 也要关。弹层是 `WS_EX_NOACTIVATE` 的顶层窗口, **`Deactivate` 不会触发**,
  不能指望它自动收起。
- **马克笔按画笔轨迹处理, 序号单击落点**: 马克笔走 `Points` 并在 `OnMouseMove/Up` 与画笔同分支;
  序号在 `BeginAnnotate` 中直接 `PlaceStepNumber`, 不进入拖拽。编号取现有最大值 + 1,
  撤销最后一个后复用该编号; 数字键 1..8 与工具栏按钮顺序一致。
- **F3 复制/保存失败不得关窗**: 剪贴板被占用、磁盘无权限时保留覆盖层并明确提示。
  踩过的坑: 原先先 `Close()` 再 `Clipboard.SetImage`, 失败被静默吞掉, 用户标注完的截图直接消失。
- **重复上次识别先藏自己的窗口**: 上一次结果窗口常盖在目标区域上, 直接 `CopyFromScreen` 会把结果窗口
  自己截进去。`SnipCoordinator.RepeatLastOcr` 抓屏前隐藏 `_openForms` 里的可见窗体, 抓完用
  `SW_SHOWNA` 恢复(不抢焦点); 区域只记录真正送 OCR 的路径, 且必须完整落在当前虚拟屏内。
- **Ctrl 约束拖拽只有一份几何**: 实时预览与松手提交都走 `AnnotationDrag.ConstrainEnd`;
  两边各算一份会在松手瞬间跳变。
- **选中态必须存索引, 不能存 Annotation 引用**: `AnnotationHistory.Replace` 里是
  `target.Add(a.Clone())`, 撤销/重做后整表对象全部换新。持有引用的表现是"选中框还在,
  拖动却不生效", 因为拖的是已被丢弃的副本。所有改动标注集合的路径 (新增/删除/清空/撤销/重做)
  都必须让 `_selected` 失效。
- **选中装饰不得进入 `AnnotationEngine.Draw`**: 该函数同时服务覆盖层预览与 `RenderResult` 导出,
  把手柄/虚线框写进去会被烧录到用户保存或复制的图片上。装饰只在 `SnipOverlayForm.DrawAnnotations`
  里额外调一次 `AnnotationSelectionPainter.Draw`, 且不参与导出。
  交互自检有逐像素断言守着这一条。
- **拖动标注只压一次历史**: 首次真正位移时 `Push`, 之后按增量 `Offset`; 每帧 Push 会让一次
  Ctrl+Z 只回退一个像素。已在层级端点时也不压, 避免出现"什么都没变"的空撤销步。
- **选区手柄只产出 Rectangle**: `SelectionResize` 工作在逻辑像素, 不自行换算物理像素 ——
  导出尺寸始终只由 `SnipGeometry.ExportRect` 决定, 否则尺寸徽标与实裁结果会分叉。
- **选区整体平移(框内拖动 / 方向键)只有一份几何**: 两条入口都走 `SnipGeometry.MoveSelection`
  (逻辑像素, 夹紧四边, 尺寸不变)。每帧必须用"按下时原选区 + 总位移"重算, 不能在夹紧结果上累加,
  否则贴边后反向拖动会先卡一段。`TryStartSelectionMove` 必须排在"重新框选"之前;
  3px 内视为单击, 否则双击确认会先把选区挪偏。识别模式(F1)不启用 —— 松手即识别, 没有选区停留阶段。
  方向键在 `ProcessCmdKey` / `ProcessDialogKey` / `OnKeyDown` 三处都接 (焦点路径不同),
  但成功即返回 true, 不会重复移动; 样式弹层打开时方向键只负责收起。
- **延时截图必须用 WinForms Timer**: 覆盖层是 WinForms 窗体, 必须在创建托盘/热键的 UI 线程构造;
  `Task.Delay` + 后台线程会跨线程建窗体。延时入口只放托盘菜单, 不改变 F1/F3 的即时性;
  直接按热键会取消尚未到期的延时, 避免稍后突然弹出第二个覆盖层。
- **单击只做一件事**: 选中 + 复制(受 `ClickToCopy` 控制)。翻译**不得**再挂到单击上 ——
  曾经的 `ClickToTranslate` 与复制互斥, 用户想复制就得再按 `Ctrl+C`, 这是明确被否掉的设计。
  翻译入口固定为: 悬停「译」圆钮 / 右键菜单 / `T` 键 / 工具栏「翻译」, 全部是显式动作。

### 坐标系与 DPI

- 标注几何**一律存位图物理像素**(与 `SnipOverlayForm._screen` 同坐标系),不是窗口客户区逻辑坐标。
  绘制/命中/字符定位三套坐标统一经 DPI 换算(Per-Monitor DPI v2)。
- **结果窗口的 DPI 必须取窗口自身**:`Graphics.FromHwnd(IntPtr.Zero)` 拿的是桌面 DC(主屏 DPI),
  Per-Monitor V2 下窗口移到副屏后不会跟着变,图片尺寸/命中/字符高亮会整体偏移。
  `OcrResultForm` 缓存 `DeviceDpi`(`OnHandleCreated` / `OnDpiChanged`),构造时按 96 估算、
  句柄创建后校正一次;`SetDpiFactorForTest` 是 internal 测试钩子,不得在生产路径调用。
- 覆盖层预览用 `Graphics.ScaleTransform` 缩放绘制,导出时用 `TranslateTransform` 平移 ——
  同一份数据、同一个渲染引擎,因此预览与导出**像素级一致**。
- **文字标注用字形轮廓绘制,不要退回 `TextRenderer`**:`TextRenderer`(GDI)**不跟随 `Graphics` 的
  世界变换** —— 导出时 `TranslateTransform(-裁剪原点)` 会让文字按屏幕坐标落点、被画到裁剪图外
  ("预览有字、导出/识别结果里没有");高 DPI 预览的 `ScaleTransform` 同理(错位且字号偏大)。
  它还受系统 ClearType 影响:"彩色文字 + 白描边"会混出蓝/橙彩边;用 8 次偏移伪造描边更会叠出粉边。
  因此 `AnnotationEngine.DrawText` 改为 `GraphicsPath.AddString` 取轮廓,先 `DrawPath` 真描边再
  `FillPath` 填充;`MeasureText` 用同一套 GDI+ 字体与排版参数(`StringFormat.GenericTypographic`),
  光标/命中框因此与绘制一致。`RenderChecks` 守着:导出平移后文字仍在图内、预览缩放后位置正确、
  文字区域没有偏蓝像素。
- **贴图窗口的尺寸也要换算**:`PinnedImageForm` 收到的是**物理像素**位图,而 `ClientSize` 是
  **逻辑像素**。必须除以 DPI 因子,否则 150% 缩放下贴图被放大 1.5 倍且只画出左上角一部分。
  绘制时同样要按 `ClientSize` 尺寸还原,不能直接 `DrawImageUnscaled`。
  DPI 必须取窗口自身的 `DeviceDpi`(不能 `Graphics.FromHwnd(IntPtr.Zero)` 取主屏桌面 DC),
  且 `ClientSize` 要在 `OnLoad` / `OnDpiChanged` 落 —— `OnHandleCreated` 太早:
  `CreateHandle` 之后还会执行 ApplyClientSize/UpdateStylesCore 再改一次尺寸
  (实测 300x200 被改成 300x239)。
- **贴图的窗口语义已收进 `PinnedWindowBase`**: 三种贴图 (图片/文字/色块) 只在"画什么"上不同,
  置顶/不激活/标题栏拖拽/DPI 落尺寸/鼠标穿透都在基类。新增贴图类型不要另抄一份 `CreateParams`
  或 `OnDpiChanged` —— 上面那些坑已经踩过一遍。
- **鼠标穿透必须留托盘出口**: `WS_EX_TRANSPARENT` 生效后窗口收不到任何鼠标消息, 用户既右键不了,
  也点不到菜单。`PinnedRegistry` 静态持有活着的贴图, 托盘「贴图 → 取消全部鼠标穿透」是唯一恢复途径。
  新增任何"可穿透"的窗口类型都必须 `PinnedRegistry.Register(this)`, 否则穿透后无法收回。
- **`WS_EX_NOACTIVATE` 的正确值是 `0x08000000`**: 旧代码写成 `0x0800`, 那不是任何有效的 WS_EX 位,
  等于从未设置过 (贴图用字面量躲开了)。修正常量后 `TrayController` 的宿主窗口**必须去掉该标志** ——
  不可激活的窗口无法成为前台窗口, 右键菜单会弹出后立刻消失。贴图窗口要用它 (不抢输入焦点),
  托盘宿主窗口不能用它。
- **文字贴图不要用 `TextRenderer`**: 分层/半透明窗口上 ClearType 会产生彩边,
  用 `Graphics.DrawString` (GDI+ 灰度抗锯齿) 与 `MeasureString` 测量。
- **多屏定位必须夹紧到"目标屏",不能按虚拟屏**:覆盖层客户区横跨整个虚拟屏,提示条按 `ClientSize`
  居中会横跨接缝,工具栏按虚拟屏夹紧则贴着左屏右边缘框选时会整条跑到右屏。统一走
  `SnipGeometry.PickScreen`(取重叠面积最大的屏) + `ToolbarLocation`;屏幕矩形换算到客户区必须
  除以 `ScaleFactor`(`ScreenRectToClient`)。结果窗口同理:`StartPosition.CenterScreen` 永远主屏,
  必须 `Manual` + 在截图选区所在屏的工作区居中(剪贴板路径取光标所在屏),尺寸收缩也不能再用
  `SystemInformation.WorkingArea`(同样是主屏)。

### 窗口 / 焦点(WinForms 的坑)

- **抓屏失败不能让进程崩溃**: 副屏休眠/刚断开、锁屏、远程会话切换时, 对整个虚拟屏
  `CopyFromScreen` 会抛 Win32Exception "句柄无效" (实测发生)。`SnipCoordinator.StartCore`
  必须捕获并弹可操作的提示, 保住托盘进程; `RepeatLastOcr` 已有同样的兜底
  (返回 `RepeatOcrStatus.CaptureFailed` 并写日志, 由调用方提示)。
  新增"加载屏幕画面"的入口要照此处理。
- **消息泵不得裸 catch**: 手动消息循环的异常必须写 `AppLog`; 单次异常降速继续,
  连续 5 次失败弹窗说明后退出 (成功完成一轮即清零), 否则进程会半死还占着热键。
- **窗体资源只有 `Dispose(bool)` 一个释放点**: `OnFormClosed` 只做取消/退订并调用同一个
  幂等的 `ReleaseResources()`; 构造函数失败必须 `Dispose()` 后原样 `throw`
  (`Close()` 不触发 `FormClosed` 的路径因此不会漏掉全屏位图)。
- **覆盖层必须自己抢前台**:`Form.Show()` 只显示、**不激活**。必须在 `OnShown` 里用
  `AttachThreadInput` 挂到当前前台线程再 `SetForegroundWindow`(后台进程直接调用会被前台锁定拒绝),
  否则表现为"能框选、能点工具栏,但打字没反应"。
- **覆盖层设了 `KeyPreview = true`**:文字编辑期间必须同时在 `ProcessCmdKey`/`ProcessDialogKey`
  让行,否则输入的数字会被当作工具快捷键吞掉。
- **输入文字的显示不走子控件**:覆盖层在 `OnPaint` 里整屏绘制底图,`SupportsTransparentBackColor`
  依赖的"父窗口先画背景、子控件再叠加"协作在此**不成立**,透明子控件会被父窗口整屏绘制覆盖
  (实测打字前后 **0 像素**差异)。因此文字显示由覆盖层自己的 `DrawEditingText` 完成,
  `TextEditorOverlay` 被放到屏幕外、仅承担接收键盘输入(焦点与可见性无关)。
- **贴图关闭按钮必须先于拖动拦截**: 图片贴图右上角的「×」是常驻半透明圆钮, 若点击落进基类的
  左键拖动分支 (`WM_NCLBUTTONDOWN + HTCAPTION`) 就会变成"开始拖窗口"。绘制、命中与光标共用
  同一个 `CloseButtonRect`; 边框是内白外黑各 1px 的双色边 (单色黑边在深色截图上会消失,
  用户实测反馈"没有边框")。
- **贴图窗口拖动用 `WM_NCLBUTTONDOWN + HTCAPTION`,不要自己算鼠标偏移**:
  自己实现要处理"鼠标移出窗口/被遮挡/高 DPI 换算"一堆边界,交给系统的标题栏拖拽逻辑则全部自动正确
  (它内部用屏幕坐标与鼠标捕获)。调用前必须 `ReleaseCapture()`,否则 WinForms 自己的鼠标捕获
  会让系统的拖拽循环收不到消息。贴图另设 `WS_EX_NOACTIVATE` 且重写 `ShowWithoutActivation => true`,
  避免钉住时抢走用户正在输入程序的焦点 —— 注意 `ShowWithoutActivation` 是**只读属性, 只能重写**,
  直接赋值编译不过。
- **贴图按钮只加在 F3(图片)模式**:OCR 模式的产物是文字,钉一张原图没有意义。
  实现上由 `AnnotationToolbar.ShowPin` 控制:隐藏时必须同时从 `ComputeLayout` 与命中去掉,
  不能只改可见性 —— 否则会留下一个"可点但 `PinToScreen` 直接 return"的假按钮。

### 并发 / OCR

- `OcrService` 的 **取引擎与推理必须在同一个 `lock (_gate)` 内**完成,
  否则切换档位时 `Dispose()` 会打断另一线程正在进行的 `Run()`。
- 档位切换只写 `_requestedProfile`(`Volatile`,int)并置脏,真正加载发生在**下一次识别的后台线程**上,
  不阻塞 UI。
- **推理不锁图**:识别前对位图做瞬时 `LockBits` 拷贝到 `byte[]`,推理在独立缓冲上进行,
  不持有位图锁,UI 线程可随时重绘。
- **CTC 对齐默认开启**:`OcrService.Recognize` 以 `returnCtcAlignment: true` 调用带该参数的重载,
  每行会多出 `CtcSpans`。实测 Tiny 档开关的 p50 差异在测量噪声内(两次 20 轮: +0.9% / -5.2%),
  换来逐字真实框;关掉会让 `OcrGlyphLayout` 整体回退到权重估算,选词精度下降。
  改引擎调用重载后必须真跑 AOT publish 并运行产物。
- `HotKeyManager` 换键时**先注册新键(用 probe id),成功后才注销旧键**,失败则回滚保留原热键,
  避免"换失败导致两个热键都没了"。
- **虚拟键码别手算**:`VK_F1 = 0x70` 起算,所以 `VK_F3 = 0x72`、`VK_F4 = 0x73`。
  踩过的坑:默认值和「恢复默认」都曾把 **F3 写成 `0x73`(实际是 F4)** ——
  表现为「按 F3 毫无反应,按 F4 反而截图」。因为显示走的是 `HotKeyManager.KeyName`(由 vk 反推,
  所以界面老老实实显示"F4"),代码注释与 README 却写着 F3,两边对不上、排查方向被完全带偏。
  `KeyName` 是唯一可信的名字来源;**写死键码时必须同时核对 `KeyName` 的输出**。
- 改**默认热键**不只改 `AppSettings` 的初值 —— 错误值可能已经**落盘**到老用户的 `settings.json`,
  必须像 `SettingsStore.Load` 里那样做一次性迁移,否则老用户升级后症状依旧。
  迁移判据要收窄(这里要求整组值等于旧版默认组合),**别无条件改写**,否则会悄悄抹掉用户刻意的选择。
- **两个热键的修饰键必须各存一份**:早期 `HotKeyForm` 只把第一个框的修饰键交出去,而 `RegisterAll`
  对两项共用同一组 —— 第二个框可以显示 `F3`、实际注册的却是 `Ctrl+F3`。现在
  `hotKeyModifiers` / `hotKeyImageModifiers` 各自独立;新字段用 **-1 表示"旧配置没有这一项"**,
  由 `SettingsStore.Normalize` 继承旧值。**首次运行与配置损坏回退也要走 Normalize**,
  否则 -1 会被当成位掩码传给 `RegisterHotKey`(注册全部失败)。
- **托盘菜单与提示里的按键文案必须动态生成**:菜单项和 `szTip` 曾写死 `F1/F3`,改键后界面与事实不符。
  用 `ModifyMenu`(按命令 ID) + `Shell_NotifyIcon(NIM_MODIFY)` 刷新,**不要重建菜单** ——
  `ShowMenu` 依赖菜单项 ID 稳定来还原命令。

### 设置读写

设置落盘到 `%LOCALAPPDATA%\SnipasteOCR\settings.json`。所有异常一律吞掉并回退默认值 ——
**设置读写失败绝不能让程序崩溃或无法启动**。新增字段走 `AppSettings` + `SettingsStore.Update`。

新增字段若需要"旧配置没有时继承另一个字段",在 `SettingsStore.Normalize` 里做,并保证
**三条加载路径(文件存在 / 首次运行 / 反序列化失败)**都经过它;判据只看哨兵值,不要无条件改写用户显式存过的值。

布尔开关类新字段(如 `ClickToCopy`)直接给属性初值即可:旧 JSON 缺字段时反序列化会保留初值,
显式存过的 `false` 也不会被覆盖。结果窗口每次单击都读 `SettingsStore.Current`,因此托盘里切换开关后,
已经打开的结果窗口会立即响应,不需要重启或重建窗口。

### 翻译 (可选联网)

- **默认不联网**: OCR / 标注路径不得引用网络代码;只有结果窗口的「翻译」按钮、
  悬停「译」圆钮、右键「翻译此块」或 `T` 键发请求。新增任何自动化触发都必须经过显式用户动作。
- **接口地址可指向本机模型, 但绝不能静默回退**: 翻译设置里的 `TranslateBaseUrl` 留空 = DeepSeek
  官方端点; 填 `http://127.0.0.1:11434/v1` 之类的 OpenAI 兼容地址即用用户自己的 Ollama / LM Studio,
  文字不出本机、无需 Key。**非法地址必须直接报错**, 不得回退官方端点 —— 用户填本机地址的本意是
  不出网, 悄悄发给云端是隐私事故。地址解析只有 `TranslateClient.TryResolveEndpoint` 一份
  (留空/补 `/chat/completions`/已带则不重复追加), 界面主机文案走 `DisplayHost`。
- **DeepSeek 专有请求字段只在官方端点下发**: `thinking` 字段对 Ollama / LM Studio 等严格网关
  可能直接 400; 自定义端点时必须整个字段不出现 (`BuildRequestBody` 的 `disableThinking`)。
  空 Key 时也不要发 `Bearer ` 认证头, 多数网关会判成无效凭据。
- **本机模型不要求 API Key**: `IsReady` / `EnsureTranslationReady` 在有自定义接口地址时放行空 Key,
  真需要鉴权时服务端会返回 401 并提示填写。错误文案保持厂商无关 ("翻译服务余额不足" 而非
  "DeepSeek 余额不足"), 否则本机模型下的提示会误导用户。
- **下载路径与本地布局必须分开**: 上游 ModelScope 从 2025-07 起把三个 ONNX 权重放在
  `onnx/` 子目录 (`onnx/encoder_model_quantized.onnx` 等), 而 `MarianTranslator` 是按
  `目录 + 扁平文件名` 加载的。`OfflinePackFile.RemotePath` 只决定下载 URL, 本地仍写
  `en-zh/encoder_model_quantized.onnx`。把两者混成一个字段的后果是 **下载 404** 或推理找不到文件。
  改清单后必须对每个文件真发一次请求 (或 HEAD) 确认路径与字节数, 不能只看本地已装过。
- **下载失败要给可操作提示**: 不要用 `EnsureSuccessStatusCode` —— 它只会把
  "404 (Not Found)" 原样弹给用户。按状态码区分 404 (上游路径变了) 与其它 HTTP 错误,
  文案里带上下载路径与"更新程序/检查网络"。
- **空 User-Agent 会被 CDN 拒绝**: ModelScope 文件接口 302 到 CDN 后, 空 UA 直接返回 403
  (实测 `curl -A ""` → 403, 任意 UA → 206)。`HttpClient` 默认不发 UA, 下载客户端必须显式设置,
  否则用户看到的是"下载失败（HTTP 403）", 与路径错误的 404 混在一起很难排查。
- **离线翻译包只按需下载, 权重永不进 exe**: `OfflineTranslationPack` 里 14 个文件
  (2 方向 × 7) 的 SHA256 与字节数全部写死; 下载先写 `.part`, 校验通过才原子改名。
  **不要**为了"开箱即用"把权重放进仓库/嵌入资源 —— 每方向 172 MB, 会让 exe 涨到 500 MB。
  上游模型变更时表现为"校验失败", 这是期望行为, 不要放宽成"大小对就算"。
- **下载落点优先便携目录**: `PortableRoot` = exe 同级 `models\translate`, 可写就用它
  (绿色版拷走 exe + models 即可); 不可写 (Program Files) 回退 `AppDataRoot`。
  读取时两个位置都认 (`DirectoryOf`), 升级用户已有的 AppData 模型不会被判成"未安装"。
  删除必须两个位置一起清。
- **启用离线后不得回退云端**: `PreferOfflineTranslation` 为 true 时, 离线包缺失或目标语言
  不是中英必须直接报错 (`LocalTranslation.TryCreatePlan`), 由调用方停住并提示去下载;
  **任何情况下都不能**在用户勾了"离线"后改发接口地址 —— 那是隐私事故。
- **离线推理的三个静默坑** (改引擎前必读): ① spm id ≠ 模型 id, 必须经 `vocab.json` 按片名换算,
  混用不报错但译文全是胡话; ② 必须用拆分版 `decoder_model` + `decoder_with_past_model`,
  merged 版在 ORT 上会把 encoder past 透传出坏形状; ③ `Run` 返回的张量随结果集释放失效,
  当下一轮 past 前必须 `Clone`。另外输入一律按名字取 (decoder 的输入顺序不是直觉顺序)。
- **ONNX Runtime 原生库不许出现在发布目录**: AOT 发布默认会把 `onnxruntime.dll` (20MB)
  摆在 exe 旁边, 破坏"单文件"。csproj 里把它嵌成 `EmbeddedResource`
  (`LogicalName=SnipasteOcr.Native.OnnxRuntime.dll`) 并在 `ComputeFilesToPublish` 后
  剔除 `onnxruntime*`, 运行时由 `OnnxNativeLoader.EnsureLoaded()` 解压到
  `%LOCALAPPDATA%\SnipasteOCR\native` 并注册 `DllImportResolver`。
  **改包版本时两处版本号要一起改**, 且必须真跑一次 AOT 发布并运行产物验证。
  这条链上有四个实测坑, 缺一个都会表现为"翻译必崩"且报错完全指错方向:
  ① `$(NuGetPackageRoot)` **可能不带尾部反斜杠** (本机为 `D:\Nuget\.nuget\packages`),
     写成 `$(NuGetPackageRoot)microsoft.ml.onnxruntime\...` 会让 `Exists` 恒为 false,
     ONNX 资源**从未嵌入**; exe 照常启动, 直到点翻译才报
     `Unable to find an entry point named 'OrtGetApiBase'` —— 因为默认 DLL 搜索命中了
     `C:\Windows\System32\onnxruntime.dll` (其它软件装的版本)。csproj 现在用显式
     `OnnxRuntimeNativeDll` 属性并在 AOT 构建期 `Error` 兜底; 发布后 exe 应比无资源时大约 20 MB,
     体积没变就说明又没嵌进去。
  ② `SetDllImportResolver` 必须注册在 **`Microsoft.ML.OnnxRuntime` 程序集**上, 不是本程序集:
     `[DllImport("onnxruntime")]` 写在 OnnxRuntime 的托管封装里, 注册到本程序集等于没注册。
  ③ AOT 单文件下资源缺失时**必须抛明确错误**, 不能回退默认解析 —— 否则只会得到上面那条
     入口点异常, 与"模型没装/路径不对"完全无关。
  ④ `OnnxNativeLoader._loaded` 只能在解析器注册成功**之后**置位: 提前置位会让首次失败时的明确错误
     只出现一次, 第二次调用静默返回、又退回 System32 的默认搜索 (即上面那条 `OrtGetApiBase` 错误);
     解压失败 (杀软占用/目录只读) 也会让离线翻译在整个进程生命周期内失效且无法重试。
- **翻译不占用单击**: 单击永远是"选中 + 复制"。悬停按钮画在检测框外侧, 因此指针移上去时
  `HitTest` 会返回 -1 —— 命中必须靠 `TranslateHoverButton.Compute` 的粘滞区 (`Hover`) 把行号留住,
  否则按钮会在指针碰到的瞬间消失。点击也在**松手**时触发 (`_hintPressLine`),
  不能在 `MouseDown` 里直接发请求: 首次翻译会弹同意/Key 对话框, 那时左键还没松。
- **呈现规则**: 恰好一个整块 → 图片下方的译文面板; 多行/部分选中/全部 → 独立译文窗口。
  三种入口 (悬停/右键/`T`) 必须走同一套判定 (`TranslateCurrent` / `TranslateBlock`),
  不要各自决定开窗还是贴条。
- **译文面板在图片之外, 不是浮层**: 它是窗口的一部分 —— 图片视口 = 客户区 − 工具栏 − `_panelHeight`
  (`ImageRect` / `ImageViewport` / `ComputeFitScale` / `FitWindowToImage` / 缩放锚点都必须扣掉面板)。
  面板出现时窗口向下加高 (`SyncPanelHeight` → `_panelGrowth`), 收起时减回去;
  底边贴屏时先上移窗口, 实在放不下才让视口变矮。**不要**再退回"把条画在图片上"的实现:
  遮住截图最后几行是用户明确否掉的做法。
- **面板高度按内容算, 并双向夹紧**: `DesiredPanelHeight` 用正文实际换行高度, 上限
  `TranslationBarLayout.MaxPanelHeight` (200 且不超过视口一半)。文字必须裁到正文矩形 (`SetClip`)。
- **面板命中先于文字块** (`HitTranslationBar`), 否则点关闭/复制会选中背后的文字;
  面板内的空白区域等同拖动窗口。
- **译文面板必须能复制译文**: 面板上提供「复制译文」按钮 (关闭图标左侧);加载中/失败态置灰且
  命中退化为拖动,不得把"正在翻译…"或错误提示复制出去。按钮文案必须写明"译文" ——
  原文在单击时已经进了剪贴板, 两个"复制"看起来一样才让人以为功能冲突。不要依赖整条单击复制 ——
  面板内拖动窗口与复制是两种意图。
- **译文窗体居中到 owner 所在屏**: 用 `Screen.FromControl(Owner).WorkingArea` 手工居中,
  不要用 `CenterParent` —— 结果窗口无边框且常贴屏幕边,以它为基准会把译文窗体推出屏幕。
- **单块翻译的取消要成套**: 连点别的块先 `Cancel` 上一次请求(旧译文不得后到覆盖新译文);
  窗口关闭只 `Cancel` 不提前 `Dispose` CTS,由请求任务的 `finally` 释放。
- **首次知情同意**: `TranslateConsentGiven` 未置位不得发送;只发 OCR 文字,不发截图;
  同意状态持久化,剪贴板识别路径复用同一状态,不能每个窗口弹一次。
- **提示词必须是指令, 不能是描述**: user 消息是"把 <原文> 之间的内容翻译成{目标}，只输出译文"，
  system 里**不得**出现"原文已是目标语言就原样返回"这类后门 —— 那句话会让模型把英文原样吐回来
  (用户看到"英译中还是英文")。改提示词时用 `TranslateClient.BuildUserMessage` 统一生成。
- **回显要重发一次并标注**: `LooksLikeEcho` 判定"目标中文却无汉字 / 目标英文却无拉丁字母",
  先用 `emphasize` 版请求重发一次; 仍是原文则返回 `Echo = true`, 界面在标题标注「疑似未翻译」,
  不静默当成好译文, 也不硬判失败 (纯代码/型号名本来就可能不产生目标语言字符)。
- **默认自动方向**: 配置为 `AppSettings.AutoTranslateTarget` 时, 中文原文译英文、英文原文译中文;
  显式目标语言不得被自动覆盖。方向判断只用于选目标 (`TranslateClient.ResolveDirection`),
  不是通用语言识别服务。
- **思考模式必须显式关闭**: 请求体固定 `{"thinking":{"type":"disabled"}}`。官方默认开启,
  `reasoning_content` 按输出 token 计费,费用与延迟会放大 3~10 倍。
- **JSON 必须源生成**: 请求/响应用 `TranslateJsonContext`;新增 DTO 要加 `[JsonSerializable]`,
  不得使用反射式序列化。
- **Key 不明文落盘**: `AppSettings` 新增 string 会被自动写进 settings.json;Key 必须经
  `ProtectedKey`(DPAPI + 固定 entropy)加密后存 `TranslateApiKeyProtected`。解密失败提示重新输入,
  不得回退明文;Key 不进入异常消息、状态栏或日志。
- **错误映射与重试**: 401/402/422 不重试;429/503 最多退避重试一次;只把中文可操作提示给用户,
  不把原始 JSON / 异常栈直接抛到界面。
- **测试不联网**: 离线自检用固定 JSON 断言请求体/解析/错误映射;交互自检向 `TranslateForm`
  注入假翻译回调,不得发起真实请求。
- **交互自检必须用 `TranslateForTest` 注入假回调**: 结果窗口的悬停「译」/`T` 键用例只能断言
  "译文面板出现/图片不被遮挡/剪贴板未变/不重复计费", 不得向真实 API 发请求。测试通过反射取
  `TranslatePlacement` 拿到按钮矩形, 并把鼠标先移到块上 —— 按钮在块外侧, 没有 hover 行就点不到。

### 本机 API (`LocalApiServer` / `LocalApiHttp` / `LocalApiJson`)

- **默认关闭 + 单独知情同意**: 只有 `LocalApiEnabled && LocalApiConsentGiven` 才启动监听。
  "允许联网翻译" (`TranslateConsentGiven`) 不等于"允许本机任意程序调用" —— 两条同意必须分开,
  否则是绕过用户的隐私事故。启用文案要写明"本机其它程序可以发送任意文本"。
- **只绑 `IPAddress.Loopback`, 不提供监听所有网卡选项**: 用 `TcpListener` 自己解析 HTTP/1.1
  子集; **不要**改用 `HttpListener` (HTTP.sys + URL ACL, 官方已不推荐) 或 Kestrel
  (把 ASP.NET 框架拖进单文件)。`OPTIONS`/CORS 默认不实现。
- **所有端点 (含 `/health`) 都要求 Bearer Token**: 少一个例外就多一条无需鉴权的探测面。
  Token 32 字节随机 (`GenerateToken`), DPAPI 加密存 `LocalApiTokenProtected`, 常量时间比较。
- **校验顺序固定**: 解析失败 → 400/413; 非环回 `Host` → 403 (防 DNS rebinding); Token 错 → 401;
  未知路径 → 404; 方法不对 → 405 + `Allow`; 非 JSON → 415。顺序不能倒: 先鉴权再报 404
  会泄漏路径存在性。
- **头体读取必须保留"多读的字节"**: `ReadHeadAsync` 一次 `ReadAsync` 可能把头与体一起读进来。
  早期实现只取 `\r\n\r\n` 之前的部分、把多读的字节丢掉, 然后继续从 socket 读请求体 ——
  实测 POST 永久卡住 (15 秒超时)。必须把 `TotalRead - HeadLength` 作为体前缀交给
  `ReadBodyAsync`。改这一段时 `LocalApiCheck` 的 POST 用例是守门断言。
- **提前拒绝也必须排空请求体**: 403/401/404/405/413/415 都在读体之前返回, 此时直接 close, 接收队列里
  还有未读字节 —— Windows 会用 RST 代替 FIN, 客户端连刚写出的 JSON 都读不到 (实测 3KB 体即可复现;
  更小的体只是碰巧与请求头在同一次读里被读走)。统一走 `RespondAndDrainAsync` (写响应 →
  `Shutdown(Send)` → 排空 ≤1MB / 300ms), **不要换回 `RespondAsync`**。自检必须用裸 TCP 并在发完后
  停 150ms 再读: `HttpClient` 读得快, 有时会赢下"响应先到、RST 后到"的竞态, 断言就失去守门意义。
- **JSON 全部源生成**: 新 DTO 必须登记到 `LocalApiJsonContext`; 响应里 OpenAI 的 snake_case 字段
  (`finish_reason`/`prompt_tokens`/`owned_by`) 用 `[JsonPropertyName]`, 不能靠 camelCase 策略猜。
- **离线/云端判断只有 `TranslationRouter` 一份**: UI 与 API 都调用它, 不得在服务端另写
  "先试离线再换云端"的分支。离线模式包缺失/方向不支持 → 409 `offline_pack_missing` /
  400 `target_not_supported`, **绝不回退云端**; 官方端点需 `LocalApiAllowCloud` (403) +
  `TranslateConsentGiven` (503) + Key (503); 自定义端点视为用户显式配置, 不受此开关限制。
- **所有错误都是 JSON, 不弹窗**: API 路径不得调用 `MessageBox`/设置对话框;
  异常详情只写 `AppLog`, 返回中文提示 + 稳定 `code`。`/v1/chat/completions` 只支持
  `stream=false`, `stream=true` 明确 400。
- **生命周期与"不骗人"**: 端口/Token/启用状态变化都 `Stop` 后重建; 新端口启动失败回滚旧端口,
  回滚也失败就把 `LocalApiEnabled` 落盘为 false 并提示。启动失败不能只留一个勾着的复选框。
- **限长与并发**: 头 16 KB / 体 256 KB / 读 15 秒 / 翻译 60 秒 / 并发 1 / 队列 4 (超出 429)。
  改这些常量要同步 `LocalApiHttp` 的字面量与 README。
- **请求/译文/Token 不写日志**: `AppLog` 仍只记异常; 不要把方法/路径/体加进正常路径日志。
- **`/health` 必须只读**: 不能为了"报告离线包状态"调用会创建目录/写探针的路径。
  `OfflineTranslationPack.IsInstalled` 已改成直接检查 PortableRoot 与 AppDataRoot 两个位置,
  不再经过 `WriteRoot`; 高频端点引入磁盘写入会变成难以察觉的副作用。
- **测试必须覆盖字节边界**: `LocalApiCheck` 用真实 `TcpListener` + 裸 TCP 断言 Host/chunked/超大
  `Content-Length`/401 顺序; 只测纯函数会漏掉"头体同包"这类 bug。交互自检只构造设置窗口
  (不点保存), 不得改写用户真实配置。

### 开机自启 (`StartupRegistration`)

- 写 **HKCU** 的 `Software\Microsoft\Windows\CurrentVersion\Run`,不用 HKLM(HKLM 需要管理员权限,
  会触发 UAC,与"单文件绿色工具"的定位冲突)。
- 用 `Environment.ProcessPath` 取自身路径,**不要用 `Assembly.Location`** ——
  单文件/AOT 下它返回空串(见 ILC 的 IL3000 告警),写进注册表就成了无效项。
- 写入时路径**必须用引号包裹**,否则含空格的路径会被系统按第一个空格截断。
- 与 `SettingsStore` 同一约定:**任何异常一律吞掉并返回 false**,注册表被策略锁定时只是自启不生效,
  绝不能影响程序其它功能。
- **勾选状态以注册表为准,不以设置文件为准**:用户可能在任务管理器里手工禁用它,
  这时若还显示"已勾选"就是在骗人。启动时以设置文件为准去**修注册表**(单向),不要反向覆盖设置。

### 防休眠 (`SleepPreventer`)

- **只用 `SetThreadExecutionState`,禁止用"定时微移鼠标"**:模拟鼠标移动会被本程序**自己的全屏
  覆盖层**反噬 —— F1/F3 框选与标注期间光标被偷偷移动会破坏框选;用户正在拖拽时还会被抢走鼠标。
  官方 API 不产生任何输入事件、不移动光标,是同样目的下唯一正确的入口。
- **必须由常驻线程调用**:该状态是**线程级**的,线程一退出就失效。所以只在 `Program.Main`
  (主消息循环线程) 上调用。若图省事丢进 `Task.Run` 或定时器线程,防休眠会随该线程结束悄悄失效 ——
  表现为"开了但没用"且没有任何报错。
- **三个标志一个都不能少**:`ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED`。
  只给 `ES_SYSTEM_REQUIRED` 时显示器照样息屏,用户看到的就是"屏幕黑了",等于没做。
  关闭时**只传 `ES_CONTINUOUS`**(不是 0) —— 传 0 在部分系统上不会清除而是被忽略,变成"关不掉"。
- **返回值是"调用前的旧状态",不是新状态**,别拿它直接当成功与否的判据。实测:
  开启返回 `0x80000000`、关闭返回 `0x80000003`、传 0 返回 `0x80000000` —— 后两者明显不是
  "本次请求的新状态"。判定只需 `result != 0`(0 = 失败)。
- **勾选以实际生效为准**:`SleepPreventer.IsActive` 记录真实结果,调用失败就不勾选、并把设置改回
  false —— 与开机自启同一套"不骗人"约定。
- **能力边界如实写在文案里**:只防空闲触发的休眠/息屏;**拦不住**合盖、电源键、开始菜单睡眠、
  屏保/策略锁屏。因此菜单文案是"防止电脑休眠",不要写成"保持屏幕常亮"这类做不到的承诺。
- 与 `SettingsStore`/`StartupRegistration` 同约定:**任何异常一律吞掉并返回 false**,不影响其它功能。

---

## 代码风格

- 全部注释、XML doc、`Console` 输出、提交信息用**中文**;标识符用英文。
- 文件头/类型/方法写 XML doc 说明**为什么这么做**,尤其是反直觉的取舍和踩过的坑
  (现有代码普遍记录"曾经怎么错、为什么改成现在这样"),新增代码请沿用这个习惯。
- 私有字段 `_camelCase`,常量 `PascalCase`,集合用集合表达式 `[]` / `[.. x]`。
- `Nullable` + `ImplicitUsings` 全程开启。`AllowUnsafeBlocks` 已开,但优先用
  `Marshal.Copy` 而非 `unsafe`(见 `OcrService.Snapshot`)。
- 文件名空间:`src/Annotations/*` 用 `SnipasteOcr.Annotations`,`NativeMethods.cs` 用 `SnipasteOcr.Native`,
  其余 `SnipasteOcr`。
- 自检工程**链接产品源码**而非复制(`<Compile Include="..\..\src\..." Link="..." />`),
  保证验证对象就是出货代码。新加的待验证文件要同步加进 `AnnotationTests.csproj`
  (或用 `InteractiveTests.csproj` 的通配 `..\..\src\**\*.cs`)。
- 测试断言用具名 `CheckRunner`,不要各写一份 `int passed` + `Check(...)` 样板。
- 断言应先断言行数/长度再做逐项索引,否则实现漂移时会抛 `IndexOutOfRange` 让整个自检崩掉,
  而不是报一条 FAIL。
- **输入端到端工具必须检查调用结果**:DriveTest 的 `INPUT` 结构体曾少了联合体内存(x64 应为 40 字节),
  `SendInput` 一直静默失败(返回 0),但日志照常打印"已输入文字" —— 端到端验证形同虚设,
  真正的导出 bug 因此被掩盖。注入类 API 的返回值/错误码必须检查,否则"测试通过"没有意义。
- **测试辅助函数本身也要写对**:`SplitLines` 曾把 `Split('\n', RemoveEmptyEntries)` 写在
  `TrimEnd('\r')` **之前**,于是 CRLF 文本里的空行被切成 `"\r"`、在去空时存活下来,
  凭空多出一行 —— 断言失败指向的是辅助函数而非产品代码。判空与去尾字符的顺序要对。

### OCR 素材来源

`OcrService.Recognize(Bitmap, CancellationToken)` 接受**任意位图**,不限于截图。
因此"识别剪贴板图片"这类扩展**不需要改 `OcrService`**,只需新增取图路径并复用 `OcrResultForm`
(见 `SnipCoordinator.StartFromClipboard`) —— 这样结果窗口的选词/复制/导出行为与截图路径天然一致。

- `Clipboard.GetImage()` 可能因剪贴板被其它进程独占而抛异常。统一走
  `ClipboardImage.TryGet`, 返回 `ClipboardImageStatus` (`Ok/NoImage/Busy/Failed`);
  **只有 HResult = 0x800401D0 (`CLIPBRD_E_CANT_OPEN`) 才是"被占用"**,
  其它失败要写日志并给出"查看日志"的提示, 不能一律说被占用。

---

## 文档归档

- 评审/计划类文档的归宿是 `docs/archive/`（`ui-review.md`、`ocr-review.md`、`translate-review.md`、
  `ui-layout-review-20261125.md`、`translate-model-and-local-api-plan-20261203.md` 都在那里）。
- **任务完成时必须主动提示归档**: 代码已落地且自检通过、或计划项已交付/明确移交时,
  主动问用户"是否归档", 不要等用户想起来; 仍在进行中的计划不要提前归档。
- 归档用 `git mv` 保留历史, 文档与同名图片目录一起移; 移完要改文档内的相对图片路径,
  以及代码注释/README/AGENTS 里指向旧路径的引用。
- 归档不等于"删掉未做项": 文末补一节写归档日期、验收依据, 并把未做项的去向留在文内。

---

## 已知限制

- 仅 x64 Windows,发布产物与编译机架构绑定;中文识别为主,西文可用但非最优。
- 字符级选区优先用 CTC 真实字符框;CTC 缺失/字符数不一致/竖排行时回退到宽度权重估算
  (汉字 1.0 / ASCII 0.6 / 空格 0.35),边缘与真实字符边界可能有 1~2px 偏差。
- 竖排文字仍不支持准确选词:当前投影沿检测框顶边进行,竖排行会回退到不准确的权重估算。
- 文字标注用 GDI+ 字形轮廓绘制,**不做字体链接**:字体族缺字形时(如 emoji)不会自动回退到其它字体,
  与系统"缺字自动补字体"不同。中文由 `UiFont` 选定的字体覆盖,不受影响。
- 扩展项 F-2 跨行拖选、F-4 低分重试、F-5 多栏/竖排、F-6 隐藏识别框、F-7 保存文本/复制原图/
  重新识别、F-8 右键菜单已归档; 热键对话框高 DPI 布局 (ui-review P1-4) 因缺 150% 实机环境归档。
  详见 `docs/archive/ocr-review.md` 第十节与 `docs/archive/ui-review.md`，不要重复排期。
- **权重不进 exe**: 不要往 exe/仓库里塞翻译权重(实测 PaddleOCR 自带引擎跑不了标准 Transformer,
  NLLB 有 1.5 GB 与 CC-BY-NC 问题);理由与两条不联网路径见 README「关于「翻译」的结论」。
  要提升质量优先让用户接本机大模型, 而不是内嵌更大的权重。
