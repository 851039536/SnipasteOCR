# 功能分类体系扩展与优化计划

日期: 2026-12-04 · 基线: `3674be7` · 状态: **待实施（P1 未开始）**

**范围**: ① 审查当前"功能分类"在用户入口、代码目录、文档三处的组织方式与扩展成本；
② 定义一套统一的功能域划分，让菜单、目录、文档从同一份定义派生；
③ 给出分阶段落地方案（先菜单、后状态刷新、再设置归类、最后目录重排）。

**不包含**: 标注工具栏的布局改造（8 工具 + 样式 + 撤销组 + 3 文字按钮的宽度预算问题见
`docs/archive/ui-layout-review-20261125.md`，本文不重复排期）；三个设置对话框的视觉重做；
任何功能行为变更（本计划只改"入口的组织方式"，不改功能语义）。

**方法**: 阅读 `TrayController` / `Program` / `AppSettings` / `HotKeyForm` / `TranslateSettingsForm` /
`LocalApiSettingsForm` / `InteractiveCheck` / `SnipasteOcr.csproj` / `README.md` / `AGENTS.md`，
清点托盘菜单全部条目与命令 ID，统计"新增一个功能"需要改动的文件与位置，
并把已发生的 ID 冲突事故作为扩展性证据。

---

## 摘要

| 等级 | 结论 | 依据 |
| --- | --- | --- |
| 高 | **"功能分类"目前散落在三个互不相通的地方** | 托盘菜单按追加顺序、代码按文件名前缀、文档两套编排；三者无共同定义 |
| 高 | **新增一个功能要改 5 处，且命令 ID 手工分配** | `TrayController.cs` 的常量 / `AppendMenu` / 事件 / `switch` 分支 + `Program.cs` 订阅 |
| 高 | **命令 ID 已经撞过一次，靠注释绕开** | 贴图子菜单占用 `0x1010`/`0x1011`，本机 API 被迫从 `0x1012` 起（`TrayController.cs:34`） |
| 高 | **勾选/单选状态靠"记得调用"维持** | 4 个 `Sync*Check` 方法、9 处调用点，分布在构造期与每个 `case` 尾部 |
| 推荐 | **用五个功能域统一分类，菜单改为数据驱动** | 一张 spec 表同时决定菜单结构、命令 ID、勾选来源与测试断言目标 |
| 推荐 | **状态刷新改为"弹出菜单前统一重算"** | 从结构上消除"设置变了、勾选没变"，并删掉 4 个 Sync 方法 |
| 注意 | **P1 必须同步改交互自检的菜单断言** | 断言按命令 ID 读**顶层**菜单；条目进子菜单后 `GetMenuStringW` 查不到 |
| 注意 | **P3/P4 后置，先不动对话框与目录** | 三个 Form 都有 `internal ...ForTest` 钩子并被交互自检覆盖，合并牵动面大 |
| 注意 | **延时截图档位需要设上限** | 现在按"秒数"分组 4 项；再加 10 秒档会线性增长，应明确不新增 |

---

## 一、结论先行

1. **现在的分类是"追加式"的，不是"归类式"的。** 托盘菜单共 16 行（14 个可点条目 + 2 条分隔线），
   其中只有 3 个是子菜单，其余 11 项平铺；新功能一律追加到末尾，用户找东西只能逐行扫读。这和对工具栏的判断是同一类问题
   —— 工具栏的结论是"宽度是预算，不是上限越紧越好"（`AGENTS.md:288-291`），菜单长度同样是预算，
   只是没有写下来。

2. **扩展成本已经是线性的，而且有结构性痕迹。** 新增一项功能要动 `TrayController` 的 5 个位置
   加 `Program.cs` 的 1 个 lambda；命令 ID 手写分配，已经在贴图子菜单与 API 之间撞过一次，
   解决办法是"把 API 的 ID 往后挪"并留一条注释（`TrayController.cs:34`）—— 这正是缺少分配规则的信号。

3. **设置类功能没有归属。** 热键 / 翻译 / 本机 API 三个对话框在菜单上是三个平级项，没有"设置"
   这个分类；而"翻译"与"本机 API"是两条不同的数据出口，隐私同意不能合并
   （`LocalApiSettingsForm.cs:8-13` 已明确写了这一点）。这意味着分类不仅要"收拢"，还要"分组得当"。

4. **代码目录的分类约定只存在于文件名。** `src/` 下 70 个 `.cs`，只有 `Annotations/` 一个子目录，
   其余靠 `Ocr*` / `Translate*` / `LocalApi*` / `Pinned*` / `Snip*` 前缀识别。新增一个功能时
   "该放哪个文件、和谁放一起"没有答案，只能靠读代码。

5. **最小可行动作是 P1，不是目录重排。** P1 只动 `TrayController` 与新增一个纯数据表，
   把分组、命令 ID 分配、勾选来源三件事一次收拢；`Program.cs` 的业务逻辑完全不动。
   目录重排（P4）收益最抽象、改动面最大，应该最后做，甚至只"立规矩不搬存量"。

---

## 二、现状审查

### 2.1 三个层面的分类

| 层面 | 载体 | 现状 | 分类依据 |
| --- | --- | --- | --- |
| 用户入口 | 托盘菜单 `TrayController.cs:177-194` | 16 行（14 个可点条目 + 2 条分隔线），其中 3 个子菜单（贴图 / 识别模型 / 延时截图），其余 11 项平铺 | 无，纯追加顺序 |
| 代码 | `src/` 70 个 `.cs` | 仅 `Annotations/` 一个子目录 | 文件名前缀 |
| 文档 | `README.md:7-41`、`AGENTS.md:12-71` | 两套编排：功能视角 / 文件职责视角，均为手写 | 人工维护 |

三者之间没有派生关系：改一次菜单文本，README 功能清单与 AGENTS.md 文件表都不会自动跟着变。
`AGENTS.md:92` 甚至专门留了一条"README 结构以本文件为准"的警告 —— 那是发生过漂移之后的补救，
不是机制。

### 2.2 托盘菜单逐项清点

顺序即显示顺序，命令 ID 取自 `TrayController.cs:16-35`：

| # | 菜单文本 | 性质 | 命令 ID | 处理位置 |
| --- | --- | --- | --- | --- |
| 1 | 截图识别 (F1) | 动作 | `0x1000` | `SnipOcrRequested` |
| 2 | 截图标注 (F3) | 动作 | `0x1001` | `SnipImageRequested` |
| 3 | 识别剪贴板图片 | 动作 | `0x1007` | `OcrClipboardRequested` |
| 4 | 重复上次识别 | 动作 | `0x100F` | `RepeatLastOcrRequested` |
| 5 | —— 分隔线 —— | | | |
| 6 | 贴图 ▸ | 子菜单 | `0x1010` / `0x1011` | `PinCloseAllRequested` 等 |
| 7 | 识别模型 ▸ | 子菜单（单选） | `0x1003` / `0x1004` | `ModelProfileRequested` |
| 8 | 延时截图 ▸ | 子菜单 | `0x100B`–`0x100E` | `DelayedSnipRequested` |
| 9 | 热键设置… | 配置对话框 | `0x1005` | `HotKeyChangeRequested` |
| 10 | 翻译设置… | 配置对话框 | `0x100A` | `TranslateSettingsRequested` |
| 11 | 本机 API… | 配置对话框 | `0x1012` | `LocalApiSettingsRequested` |
| 12 | 开机自动启动 | 开关 | `0x1006` | `StartupToggleRequested` |
| 13 | 防止电脑休眠 | 开关 | `0x1008` | `PreventSleepToggleRequested` |
| 14 | 单击复制识别结果 | 开关 | `0x1009` | `ClickToCopyToggleRequested` |
| 15 | —— 分隔线 —— | | | |
| 16 | 退出 | 动作 | `0x1002` | `ExitRequested` |

两个可以直接观察到的现象：

- **命令 ID 与显示顺序已经脱钩**：`0x1002`（退出）排在最后，`0x1007`/`0x100F` 插在中段，
  `0x1010`/`0x1011` 属于子菜单。ID 只保证唯一，不表达任何分类信息。
- **四种性质混排**：动作（1–4）、对象管理（6）、引擎参数（7）、配置与开关（9–14）。
  用户想"改个设置"，视线要在 6 个子菜单与开关之间来回跳。

### 2.3 扩展成本：新增一个功能要改 5 处

| # | 位置 | 现状代码 |
| --- | --- | --- |
| 1 | 命令 ID 常量 | `TrayController.cs:16-35`，手写分配、手写注释说明冲突 |
| 2 | 菜单项挂载 | `TrayController.cs:177-194`，命令式 `AppendMenu` 序列 |
| 3 | 事件声明 | `TrayController.cs:53-105`，每个功能一个 `event Action?` |
| 4 | 命令分发 | `TrayController.cs:273-333`，`switch (cmd)` 一个分支 |
| 5 | 业务接线 | `Program.cs:67-186`，一个 lambda 订阅 |

其中 #1 和 #2 是纯机械劳动，#3–#5 是重复的样板。一个 16 项菜单的接线代码已经占了
`Program.cs` 前 200 行的一半，继续加会挤压启动逻辑的可读性。

### 2.4 已暴露的结构性问题

**（1）命令 ID 冲突，靠注释绕开。**
`TrayController.cs:34` 原文：「`0x1010`/`0x1011` 已被贴图子菜单占用, 本机 API 从 `0x1012` 起
(计划文档里的 `0x1010` 已过时)」。这说明 ID 分配曾经没有单一事实来源，而且文档与代码各写了一份。

**（2）单选依赖"ID 连续"，约束只写在注释里。**
`SyncModelChecks`（`TrayController.cs:390-393`）依赖 `CheckMenuRadioItem` 的区间语义：
`CMD_MODEL_MEDIUM` 与 `CMD_MODEL_TINY` 必须相邻。这个约束没有类型保护，也没有测试守着 ——
将来有人在两者之间插一个 ID，单选会静默失效。

**（3）勾选状态靠"记得调用"。**
四个同步方法 `SyncModelChecks` / `SyncStartupCheck` / `SyncPreventSleepCheck` / `SyncClickToCopyCheck`
的调用点是：构造期 4 处（`TrayController.cs:196-199`）+ 每个命令分支尾部 5 处
（`TrayController.cs:279-330`）。任何一条"改设置"的新路径忘记回调，就会出现
"设置已经变了、菜单勾选框没变"。目前靠每个 `case` 里手写一行维持。

**（4）三个设置对话框平级，模板重复三份。**
`HotKeyForm` / `TranslateSettingsForm` / `LocalApiSettingsForm` 各自重复
`FormBorderStyle.FixedDialog + StartPosition + ClientSize + Font + DialogTheme.StyleForm`。
这不是分类问题本身，但它是"没有设置分类"的直接后果：每个新服务都要自带一整套窗口样板。

**（5）代码目录不表达功能域。**
`src/` 70 个文件平铺，天然存在五个簇（截取 / 标注 / 识别 / 翻译 / 贴图 / 本机 API / 基础设施），
但只有 `Annotations/` 被显式建了目录，其余靠前缀。`csproj` 使用 SDK 默认 glob、没有显式
`Compile` 项（`SnipasteOcr.csproj` 全文），所以物理移动文件不会破坏构建 —— 这一点降低了 P4 的风险。

### 2.5 测试与文档的耦合点

- **交互自检按命令 ID 读顶层菜单**：`InteractiveCheck.cs:453-473` 通过反射拿 `_hMenu`，
  再用 `GetMenuStringW(hMenu, 0x1000, MF_BYCOMMAND)` 断言文案。
  一旦条目进入子菜单，在**顶层**句柄上按 ID 查不到，这些断言会返回空串 —— 这是 P1 必然要改的地方。
- **`MenuText` 辅助函数不递归**：`InteractiveCheck.cs:1669-1675`。
- **文档三处手写**：菜单文本（代码）、README 功能清单（`README.md:7-41`）、
  AGENTS.md 文件表（`AGENTS.md:12-71`）。

---

## 三、目标分类体系

### 3.1 五个功能域

按**用户的心理动作**划分，而不是按代码模块划分。这样"这个功能该放哪"有唯一答案：

| 域 | 菜单内容 | 对应代码目录 | 判据（新功能自检） |
| --- | --- | --- | --- |
| 截取 | 截图识别 / 截图标注 / 识别剪贴板图片 / 重复上次识别 / 延时截图 ▸ | `Capture/` | "拿到一张图或一段文字" |
| 贴图 | 关闭全部贴图 / 取消全部鼠标穿透 | `Pinning/` | "留在屏幕上的对象，可被管理" |
| 识别 | 识别模型 ▸（未来：语言、方向、阈值） | `Ocr/` | "影响识别结果本身" |
| 外连 | 翻译… / 本机 API…（未来：更新检查、诊断） | `Translate/`、`LocalApi/` | "数据会离开本进程或端口会被打开" |
| 设置 | 热键… / 开机自动启动 / 防止电脑休眠 / 单击复制识别结果 | `Shell/` + `Infrastructure/` | "本机偏好，随时可改回，不涉及数据外发" |
| — | 退出 | `Program.cs` | 不属于任何域 |

**为什么把"外连"单列而不并进"设置"**：这两个入口打开的是数据出口（翻译会把识别文字发到
DeepSeek 或本机端点，本机 API 会让其它程序调用翻译），与"开机自启"这类纯本机偏好不是一回事。
菜单上把二者分开，隐私边界在入口层就可见 —— 与 `LocalApiSettingsForm.cs:8-13` 的既有立场一致。

### 3.2 分类规则

1. **一个功能只属于一个域。** 无法判断时，说明它其实是两个功能（例如"导出为 CSV"属于识别结果，
   不属于截取）。
2. **菜单层级最多 2 层，单个子菜单不超过 7 项。** 与工具栏的"分组预算"同理：超了就先拆域，
   不要再往同一个子菜单里塞。
3. **动作进功能域，开关与配置进"设置"或"外连"。** 避免"设置"里出现执行动作的条目。
4. **延时截图不新增档位。** 现有 4 项（3 秒 / 5 秒 × 识别 / 标注）已覆盖主要场景；
   再加 10 秒档会变成 6 项并按秒数继续膨胀，收益低于成本。

---

## 四、分阶段方案

依赖关系：**P1 → P2** 强依赖（P2 的勾选来源由 P1 的 spec 提供）；**P3** 依赖 P1 的分组能力；
**P4** 独立，可随时做或不做。每个阶段单独一个 commit，保证可独立回滚。

### P1｜托盘菜单数据驱动 + 分组

**改什么**

- 新增 `src/TrayMenuSpec.cs`：一个**纯数据**的菜单定义表（只有字符串、枚举与委托，不引用 Win32），
  按功能域组织，并保留现有命令 ID 不变。
- `TrayController` 改为遍历 spec 递归建菜单，分发由 `switch` 改成按 ID 查委托。
- 菜单结构从"11 项平铺 + 3 个子菜单 + 退出"变成"5 个域子菜单 + 退出"。

spec 的形状（示意）：

```csharp
internal enum MenuKind { Action, Toggle, Radio, Submenu }

internal sealed record MenuItemSpec(
    int Id,
    string Text,
    MenuKind Kind,
    Func<bool>? IsChecked = null,   // Toggle/Radio 的勾选来源
    Action? Run = null,             // Action/Toggle 的执行体
    MenuItemSpec[]? Children = null // Submenu 的子项
);
```

分组表（示意，文本保留现有措辞）：

| 域 | 子项 |
| --- | --- |
| 截取 ▸ | 截图识别 (F1) / 截图标注 (F3) / 识别剪贴板图片 / 重复上次识别 / 延时截图 ▸ |
| 贴图 ▸ | 关闭全部贴图 / 取消全部鼠标穿透 |
| 识别 ▸ | 识别模型 ▸ |
| 外连 ▸ | 翻译设置… / 本机 API… |
| 设置 ▸ | 热键设置… / 开机自动启动 / 防止电脑休眠 / 单击复制识别结果 |
| （顶层） | 退出 |

**命令 ID 的分配规则**：本阶段**不重排现有 ID**（减少测试与历史的 churn），但在 spec 旁加一条
注释写死规则 —— 后续新功能按域分段申请，`0x1020` 起每域 16 个，Radio 组内连续。
新增一个离线断言（见下）把"唯一"与"连续"变成可执行约束。

**必须同步修改的两处**

1. `SyncHotKeyLabels`（`TrayController.cs:369-388`）用 `ModifyMenu` 按命令 ID 改顶层文本。
   条目进入"截取"子菜单后，必须改成对**子菜单句柄**调用，句柄在建菜单时按 spec 收集。
2. 交互自检（`InteractiveCheck.cs:453-473`、`1669-1675`）：把 `MenuText` 改成**递归**查找
   （`GetMenuItemCount` + `GetSubMenu` + `GetMenuStringW`），并新增一条断言：
   "五个域子菜单都存在，且各自项数与 spec 一致"。

**为什么这样做**

- 分组与 ID 分配从"人记"变成"表驱动"，新增功能只需在 spec 里加一行 + 在 `Program.cs` 接一个 lambda。
- 纯数据的 spec 可以在**离线自检**里断言（不需要桌面会话、不需要托盘图标），
  把项目里已经踩过的 ID 冲突变成回归项。
- 不改 `Program.cs` 的业务逻辑，风险可控。

**风险**

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| 条目进子菜单后，按 ID 查顶层文本的断言失效 | 交互自检红 | 同步改 `MenuText` 为递归；这是 P1 唯一必改的测试 |
| 用户肌肉记忆：常用项多一次点击 | 体验 | "截取"域置顶、保持域内顺序与原顺序一致；托盘菜单本身不是高频路径 |
| `ModifyMenu` 打在错误的菜单句柄上 | 改键后文案不更新 | 建菜单时按 spec 记录 `Dictionary<int, IntPtr>`，`SyncHotKeyLabels` 只查表 |
| 新增 spec 层后与真实菜单脱节 | 表改了但菜单没变 | spec 是唯一的建菜单输入，不存在第二份顺序定义 |

**验收**

- 托盘右键菜单为 5 个域子菜单 + 退出；域内顺序与原菜单一致。
- 改键后"截图识别 / 截图标注"文案在子菜单内同步更新。
- 离线自检新增 spec 断言全绿：ID 唯一、Radio 组连续、每个 Action/Toggle 有 `Run`、
  子菜单深度 ≤ 2 且单项 ≤ 7。
- 交互自检全绿（240 项基础上只增不减）。

---

### P2｜勾选状态改为"弹出前统一重算"

**改什么**

- `ShowMenu` 开头遍历 spec 中所有 `Toggle` / `Radio`，用 `IsChecked()` 重算一次勾选，
  然后弹菜单。
- 删除 `SyncModelChecks` / `SyncStartupCheck` / `SyncPreventSleepCheck` / `SyncClickToCopyCheck`
  四个方法及其 9 处调用点（构造期 4 处 + `case` 尾部 5 处）。

**为什么这样做**

把"记得调用"变成"结构上不可能忘"。现在每加一个开关就要加一个 `Sync*` 方法并记得在三个地方调用；
改完之后只需要在 spec 里写一个 `IsChecked`。

**风险**

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| 菜单打开期间状态被外部改变 | 勾选短暂过期 | 刷新点就在弹出前一刻，窗口期内变化本就不可见 |
| 首次构造时的 4 次同步被删 | 无 | 菜单在用户打开时才可见，弹出前刷新已覆盖 |
| 单选区间语义丢失 | 模型档位圆圈不动 | 刷新仍走 `CheckMenuRadioItem`，区间由 spec 保证连续 |

**验收**：模型档位切换 / 开机自启 / 防休眠 / 单击复制四项的勾选在每次打开菜单时反映真实状态；
删掉 4 个 `Sync*` 方法后无编译警告，交互自检全绿。

---

### P3｜"外连 / 设置"入口归类（不动对话框）

**改什么**：按 3.1 的分组，把三个设置对话框与三个开关分别收进"外连"与"设置"两个子菜单。
`HotKeyForm` / `TranslateSettingsForm` / `LocalApiSettingsForm` 的代码与尺寸**本阶段不动**。

**为什么后置**：菜单归类本身是低风险的，但"顺手合并成一个设置中心"是高风险的 ——
三个 Form 都有 `internal ...ForTest` 钩子（`TranslateSettingsForm.cs:36-39`、
`LocalApiSettingsForm.cs:36-40`）并被交互自检逐项断言，合并会牵动一大批测试；
而且隐私同意文案必须按域保留（翻译 vs 本机 API 不是同一件事）。

**合并设置中心的前置条件**（满足再议，不在本计划内）：
设置项总数超过 8 个，或出现跨域的联动校验。当前 6 项，不满足。

**风险**

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| 从"翻译设置…"变成"外连 → 翻译设置…" | 用户找不到 | 托盘菜单非高频；对话框标题仍保留"翻译设置"字样 |
| 合并冲动导致提前动 Form | 测试大面积红 | 本阶段明确不改 Form，写进交付说明 |

**验收**：菜单结构符合 3.1；三个对话框仍各自独立可用；交互自检全绿。

---

### P4｜代码目录按域重排（可选，建议"只立规矩不搬存量"）

**改什么**：把 `src/` 拆成与功能域同构的子目录，命名空间保持 `SnipasteOcr` 不变。

| 目录 | 收纳 |
| --- | --- |
| `Capture/` | `SnipCoordinator` `SnipOverlayForm` `SnipGeometry` `SnipMode` `SnipMagnifier` `SnipMagnifierControl` `SnipSizeBadge` `ScreenGrab` |
| `Annotations/` | 现状不动 |
| `Ocr/` | `OcrService` `OcrResultForm` `OcrText` `OcrTable` `OcrBox` `OcrSelection` `OcrGlyphLayout` `OcrConfidence` `OcrPan` `OcrModelProfile` |
| `Translate/` | `TranslateClient` `TranslateForm` `TranslateSettingsForm` `TranslationRouter` `MarianTranslator` `LocalTranslation` `OfflineTranslationPack` `ProtectedKey` |
| `LocalApi/` | `LocalApiServer` `LocalApiHttp` `LocalApiJson` `LocalApiSettingsForm` |
| `Pinning/` | `PinnedWindowBase` `PinnedImageForm` `PinnedTextForm` `PinnedColorForm` `PinnedRegistry` `PinnedImageLayout` |
| `Shell/` | `Program` `TrayController` `TrayMenuSpec` `HotKeyManager` `HotKeyForm` `StartupRegistration` `SleepPreventer` |
| `Infrastructure/` | `AppSettings` `AtomicFile` `AppLog` `ClipboardText` `ClipboardImage` `NativeMethods` `UiTheme` `DialogTheme` `WindowChrome` `UiFont` `UiShapes` `DarkToolStrip` `OnnxNativeLoader` |

**为什么后置**：目录整齐的收益是"新增功能有明确落点"，但存量重排会产生一次巨大的
`git blame` 断代，并需要全量更新 `AGENTS.md:12-71` 的文件表与 `README.md` 的结构图。
折中方案是**只立规矩**：新域（如未来的 `Update/`、`Editor/`）按新目录放，存量不动，
等某个域真的膨胀到难以浏览时再单独搬那一个域。

**风险**

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| 构建失败 | 高 | `csproj` 用 SDK 默认 glob、无显式 `Compile` 项，移动文件不影响构建；仍须每次 `dotnet build` 验证 |
| 文档路径全量失效 | 中 | 同一次 commit 内更新 AGENTS.md 文件表、README 结构图、代码注释里的旧路径 |
| `git blame` 断代 | 低 | 纯移动单独成 commit，提交信息注明"仅移动文件"；必要时用 `git log --follow` |
| 命名空间顺手改掉 | 高 | 明确不改命名空间，只改物理目录 |

**验收**（若执行）：`dotnet build` 与离线自检全绿；文档无失效路径；纯移动 commit 可与功能改动分离。

---

## 五、明确不做

- **不给标注工具栏加分类**：8 个工具 + 样式 + 撤销组 + 3 个文字按钮已占 632/650px，
  再套子菜单会让高频操作多一次点击，且直接违反 `AGENTS.md:288-291` 的宽度预算结论。
- **不做三层菜单**：`TrackPopupMenuEx` 在三层以上键盘导航与可发现性都明显变差；规则 3.2 已限定 2 层。
- **不做可配置菜单**：用户量级不需要，会引入设置迁移与"默认值分歧"两类新问题。
- **不改动结果窗口的右键菜单**（复制此块 / 翻译此块 / 翻译选中或全部 / 全选）：4 项且语义单一，
  分类收益为负。
- **不为目录整齐修改命名空间**：对 NativeAOT 无收益，纯粹增加风险面。

---

## 六、风险与回滚

| 阶段 | 主要风险 | 回滚方式 |
| --- | --- | --- |
| P1 | 菜单结构变化导致交互自检失败 | 单独 commit；spec 与菜单构建分离，回滚即恢复原 `AppendMenu` 序列 |
| P2 | 勾选刷新遗漏某个开关 | 单独 commit；四个 `Sync*` 方法与 spec 的 `IsChecked` 一一对应，逐个核对 |
| P3 | 用户找不到设置入口 | 纯菜单结构调整，回滚成本最低 |
| P4 | 构建/文档路径失效 | 纯移动 commit，`git revert` 即恢复 |

**测试门槛**（沿用 `AGENTS.md:129-134`）：

- P1 涉及菜单结构，必须跑 `InteractiveTests`（真实窗口 + 真实菜单句柄）。
- P1 的 spec 结构化断言放进离线自检 `AnnotationTests`，不需要桌面会话。
- P2/P3 只改 Win32 菜单行为，仍需 `InteractiveTests`（涉及可见性）。
- 本计划**不涉及 AOT 裁剪与模型资源**，不强制 `publish`；但 P1 新增文件后建议跑一次
  `dotnet build src/SnipasteOcr.csproj -c Debug` 确认无裁剪相关警告。

---

## 七、验收清单

**P1｜菜单数据驱动 + 分组**

- [ ] 新增 `src/TrayMenuSpec.cs`，纯数据、无 Win32 引用；
- [ ] 托盘菜单为 5 个域子菜单 + 退出，域内顺序与原菜单一致；
- [ ] 命令 ID 与现状一一对应，未发生重排；
- [ ] `SyncHotKeyLabels` 能在子菜单内更新文案；
- [ ] 离线自检新增 4 条 spec 断言（ID 唯一 / Radio 连续 / 有执行体 / 深度与宽度上限）；
- [ ] 交互自检 `MenuText` 改为递归查找，全绿。

**P2｜状态刷新收拢**

- [ ] `ShowMenu` 弹出前统一重算所有 Toggle/Radio；
- [ ] 删除 4 个 `Sync*` 方法与 9 处调用点；
- [ ] 四项开关与模型档位的勾选在每次打开菜单时正确；
- [ ] 交互自检全绿。

**P3｜入口归类**

- [ ] "外连"与"设置"两个子菜单按 3.1 拆分；
- [ ] 三个设置对话框代码零改动；
- [ ] 交互自检全绿。

**P4｜目录重排（可选）**

- [ ] 若执行：`dotnet build` 通过、离线自检全绿、文档无失效路径；
- [ ] 若只立规矩：在 `AGENTS.md` 补一节"新增文件按功能域建目录"的约定。

---

## 八、参考

- `src/TrayController.cs:16-35` — 命令 ID 常量与冲突注释；
- `src/TrayController.cs:53-105` — 16 个事件声明；
- `src/TrayController.cs:177-194` — 菜单挂载序列；
- `src/TrayController.cs:244-334` — `ShowMenu` 与命令分发；
- `src/TrayController.cs:369-388` — `SyncHotKeyLabels`（`ModifyMenu` 打顶层）；
- `src/TrayController.cs:390-441` — 四个 `Sync*Check` 与单选区间约束；
- `src/Program.cs:62-186` — 托盘事件接线；
- `src/AppSettings.cs:10-153` — 设置字段全集（20+ 项，无统一设置界面承载）；
- `src/TranslateSettingsForm.cs:36-39`、`src/LocalApiSettingsForm.cs:36-40` — 测试钩子（P3 的约束来源）；
- `tests/InteractiveTests/InteractiveCheck.cs:453-473`、`1663-1675` — 菜单文本断言与 `MenuText` 辅助；
- `src/SnipasteOcr.csproj` — 无显式 `Compile` 项，目录重排安全；
- `AGENTS.md:288-291` — 工具栏宽度预算（本文类比依据）；
- `AGENTS.md:684-692` — 文档归档规范；
- `docs/archive/ui-layout-review-20261125.md` — 工具栏分组结论，本文不重复。

- 功能内容（缺什么、按什么顺序补）见 `docs/feature-roadmap-plan-20261204.md`；
  本文只管"入口如何归类"，两份文档的分工不要混用。

> 归档时机：P1–P2 落地且自检通过后，用 `git mv` 迁入 `docs/archive/`，并在文末补实施记录。
> 仍在进行中时不要提前归档（`AGENTS.md:688-689`）。
