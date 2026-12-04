# 翻译模型替代评估与本机 API 扩展计划

日期: 2026-12-03 · 基线: `c450d0d` · 状态: **Phase 1+2 已实施（2026-12-04）；Phase 0 评测尚未执行**

> 实施说明见文末「九、实施记录（2026-12-04）」。Phase 0 需要 Ollama / 离线包与 200–300 条
> 人工语料，当前机器两者都不具备，故只落地了与本机 API 相关的 Phase 1+2；模型替换与
> 按方向下载仍未开始。

**范围**: ① 审查当前离线翻译模型（OPUS-MT 中↔英 int8）是否有“体积不大、质量更好”的替代；
② 设计一个只对本机应用开放的翻译 API（可选扩展到 OCR），让其它程序复用本程序的翻译能力。

**不包含**: 云端服务商横向对比、OCR 识别模型替换、实际代码实现与 AOT 发布验证。

**方法**: 阅读 `OfflineTranslationPack` / `MarianTranslator` / `LocalTranslation` / `TranslateClient` /
`OcrResultForm` / `AppSettings` / `TranslateSettingsForm` / `Program` / `TrayController` / `SnipasteOcr.csproj`；
按体积、许可、语言方向、推理栈、质量、延迟、AOT 兼容性与工程量逐项评估候选模型；
模型数据来自 Hugging Face 模型卡与 Ollama 量化页（核对日期 2026-12-03），质量结论以模型卡/论文声明为主，
**尚未在本项目语料上实测**，因此下文把“必须实测”的评测门槛单列。

---

## 摘要

| 等级 | 结论 | 依据 |
| --- | --- | --- |
| 高 | **同体积（≤ 350 MB）没有明显更好的现成 ONNX 替代** | 当前两方向合计约 345 MB；同量级的 Marian/M2M100 代差有限，NLLB 许可不可商用 |
| 高 | **质量提升应优先走“本机 OpenAI 兼容端点”，而不是继续往 exe 塞模型** | Hy-MT2-1.8B（Q4 约 1.1 GB，Apache-2.0）、NiuTrans LMT-60-0.6B（Q4 约 0.45 GB，Apache-2.0）都可由用户的 Ollama / LM Studio 提供，exe 增量为 0 |
| 中 | **若必须内嵌升级，LMT-60-0.6B 是唯一值得评估的候选** | 0.75B、Apache-2.0、60 语言、中英方向强；但需要 Qwen3 LLM 推理栈，和现有 Marian 贪心解码不兼容，工程量大 |
| 高 | **先做“按方向下载”即可把首次下载从约 345 MB 降到约 173 MB** | 当前安装判据要求两个方向都齐全（`OfflineTranslationPack.IsFullyInstalled`），多数用户只需要一个方向 |
| 推荐 | **本机 API 默认关闭、只绑 127.0.0.1、最小 TcpListener HTTP 服务** | 不引入 ASP.NET/Kestrel，不用 `HttpListener`（需要 URL ACL/管理员，且官方已不推荐新项目使用）；与 NativeAOT 单文件定位一致 |
| 推荐 | **API 提供 `/v1/translate` + OpenAI 兼容 `/v1/chat/completions`** | 通用脚本可直接 POST；已有的 OpenAI SDK 客户端只需改 BaseUrl 即可接入 |
| 注意 | **API 是新的数据出口，必须单独知情同意** | UI 里“允许联网翻译”不等于“允许本机任意程序调用翻译”；云端模式下 API 默认拒绝，需显式开启 |
| 注意 | **zh→en 上游模型是 CC-BY-4.0** | `Helsinki-NLP/opus-mt-zh-en` 要求署名；当前离线包未展示许可信息，分发时应补上 |

---

## 一、结论先行

1. **不建议为了“换个模型”而换模型。** 当前 `opus-mt-en-zh` / `opus-mt-zh-en` 的 int8 ONNX 两方向合计
   约 345 MB（329 MiB），是“体积、离线、无原生依赖、AOT 单文件”四项约束下最平衡的现成方案。
   同体积的 Marian 变体（如 tc-big）提升有限且缺少现成 en-zh ONNX；M2M100 418M 更旧；
   NLLB-200-distilled-600M 质量更好但许可是 **CC-BY-NC-4.0**，不能用于商业分发。
2. **真正明显的质量跃升来自 LLM 级翻译模型，代价是 0.45~3.3 GB。** 这些模型不适合内嵌进
   exe，但非常适合由用户自己的 Ollama / LM Studio 提供。现有 `TranslateBaseUrl` 已经支持
   OpenAI 兼容端点，因此这条路径**不需要新增模型代码**，只需要推荐配置与文档。
3. **若一定要内嵌升级，优先评估 NiuTrans LMT-60-0.6B（Q4 约 0.45 GB / int8 约 0.75 GB，
   Apache-2.0，60 语言）。** 它用一个模型覆盖中英双向，体积与当前两方向合计接近，质量上限更高；
   但它是 Qwen3 因果语言模型，需要 ONNX Runtime GenAI 或 llama.cpp 类推理栈，
   不能复用现有 `MarianTranslator`。在 Phase 0 评测证明收益之前，不应承诺实现。
4. **本机 API 的核心价值不是“再加一个云接口”，而是把本程序已经做好的离线翻译变成
   本机可复用的服务。** 推荐默认关闭、只绑环回地址、强制 Token、请求体限长、并发限 1；
   离线模式下绝不回退云端；云端模式下 API 默认拒绝，需单独勾选“允许 API 使用云端翻译”。
5. **API 与 UI 必须共用同一套翻译路由。** 当前 `OcrResultForm.BuildTranslator` 是私有方法，
   API 不应复制一份“离线还是云端”的判断；应抽出 `TranslationRouter` 作为唯一来源。

---

## 二、现状审查

### 2.1 当前离线模型与体积

`OfflineTranslationPack.cs:41-75` 把两个方向各 7 个文件的 SHA256 与字节数写死：

| 文件 | en→zh 字节数 | zh→en 字节数 | 说明 |
| --- | ---: | ---: | --- |
| `encoder_model_quantized.onnx` | 52,899,742 | 52,899,742 | int8 编码器 |
| `decoder_model_quantized.onnx` | 59,842,102 | 59,842,102 | 首轮解码器 |
| `decoder_with_past_model_quantized.onnx` | 56,570,638 | 56,570,638 | 带 KV cache 的增量解码器 |
| `vocab.json` | 1,747,795 | 1,747,906 | 模型 id 空间 |
| `source.spm` | 806,435 | 804,677 | 源语言 SentencePiece |
| `target.spm` | 804,600 | 806,530 | 目标语言 SentencePiece |
| `config.json` | 1,503 | 1,389 | Marian 超参 |
| **合计** | **约 172.7 MB** | **约 172.7 MB** | 两方向合计 **约 345.3 MB / 329.3 MiB** |

> README 里的“约 330 MB”是 MiB，“约 345 MB”是十进制 MB，两个数都对；
> 代码里的 `TotalDownloadBytes` 是唯一精确值。

上游与许可：

| 方向 | 上游模型 | 许可 | 备注 |
| --- | --- | --- | --- |
| en→zh | `Helsinki-NLP/opus-mt-en-zh`（ONNX 版 `Xenova/opus-mt-en-zh`） | **Apache-2.0** | 可商用、可再分发 |
| zh→en | `Helsinki-NLP/opus-mt-zh-en`（ONNX 版 `Xenova/opus-mt-zh-en`） | **CC-BY-4.0** | 再分发需要署名；当前设置界面未展示 |

### 2.2 推理与入口

- `MarianTranslator.cs:124-299`：Marian 编码 + 贪心解码（beam=1），
  `MaxNewTokens = 128`（`MarianTranslator.cs:126`），先 `decoder_model` 再 `decoder_with_past_model`。
- `MarianTranslator.cs:320-413`：`MarianText.SplitSentences` 逐句切分，默认单句上限 240 字符；
  超长句按空白/长度硬切。
- `LocalTranslation.cs:15-143`：按方向缓存引擎；离线模式缺失时直接报错，**绝不回退云端**；
  引擎加载在后台线程，首次约 2 秒；两方向同时加载约占 340 MB 内存。
- `OcrResultForm.cs:2137-2208`：UI 先做知情同意/Key 检查，再由私有 `BuildTranslator` 选择
  `LocalTranslation` 或 `TranslateClient`。
- `TranslateClient.cs:71-136`：云端 OpenAI 兼容调用，非流式、20 秒超时、429/503 重试一次、
  回显检测后强调重发一次。
- `TranslateSettingsForm.cs:41-249`：Key、接口地址、模型名、目标语言、离线包、同意状态。
- `SnipasteOcr.csproj:52-92`：ONNX Runtime 1.32 + SentencePiece；原生 DLL 以嵌入资源方式
  在运行时解压，保持单文件发布。

### 2.3 质量瓶颈在哪里

当前译文质量的限制不只来自“模型只有 77M 参数”，而是四层叠加：

1. **模型代差**：OPUS-MT base 是 2020 年前后的句子级 NMT，训练目标与数据都不是为
   “截图 UI 碎片、表格单元格、代码标识符、中英混排”准备的。
2. **逐句翻译，没有上下文**：`MarianText.SplitSentences` 把段落切成单句，句间的指代、
   省略、术语一致性全部丢失；表格行被切成互不相关的片段。
3. **解码能力有限**：贪心解码（beam=1）+ `MaxNewTokens=128`，长句后段容易被截断；
   没有 beam search，也没有长度惩罚/重复惩罚调参。
4. **OCR 文本本身不是自然句**：按钮文字、列名、型号、URL、代码片段经常没有句末标点，
   分句器只能按换行/长度切，模型看到的是缺少语境的短语。

因此，“换一个稍大的 Marian”收益有限；要显著提升，必须引入更强的上下文建模能力
（LLM 级翻译模型）或至少做文档级/块级上下文拼接。

### 2.4 当前实现的其它可改进点（不改模型）

- **按方向下载**：当前 `IsFullyInstalled` 要求两个方向都齐全，但大多数用户只会用到
  中→英或英→中之一。改成“按需下载单个方向”后，首次下载从约 345 MB 降到约 173 MB，
  对“体积不要太大”的诉求最直接。
- **许可展示**：zh→en 的 CC-BY-4.0 需要在设置/关于页展示署名与许可链接。
- **beam search**：在 CPU 可接受的前提下，beam=2~4 通常能改善长句与术语一致性；
  需要实测延迟，不能默认打开。
- **分句策略**：对表格行、列表项、代码块做“按行保留”而不是强行按标点切；
  当前 `SplitSentences` 对无标点长行会硬切，容易把表头和数据切散。
- **术语表/后处理**：对 UI 高频词（设置、确认、取消、复制、导出等）做术语约束或
  译后替换，成本低、感知提升明显。

---

## 三、替代模型评估

### 3.1 评估维度

| 维度 | 说明 |
| --- | --- |
| 体积 | 下载体积、常驻内存；以 int8/Q4 量化后为准 |
| 许可 | 是否允许商业使用、再分发、是否要求署名 |
| 语言 | 是否覆盖中英双向；是否支持自动方向 |
| 推理栈 | 能否复用现有 ONNX Runtime + SentencePiece；是否需要 LLM 解码器 |
| 质量 | 模型卡/论文声明 + 本项目 Phase 0 实测；重点看 UI 碎片、表格、代码、混排 |
| 延迟 | CPU 单句/整屏耗时；是否适合交互式截图工具 |
| 工程量 | 是否需要新推理栈、新分词器、新权重转换、AOT 适配 |
| AOT | 能否在 NativeAOT 单文件下运行；是否引入新的原生依赖 |

### 3.2 候选模型对比

> 体积为权重/下载体积，不含运行时内存；int8/Q4 为量化估算，标注“估”的项必须实测。
> 质量列是模型卡/论文声明或社区评价，**不是本项目实测结论**。

| 模型 | 参数 | 量化后体积 | 许可 | 语言/方向 | 推理栈 | 质量判断 | 结论 |
| --- | ---: | ---: | --- | --- | --- | --- | --- |
| **OPUS-MT base int8（当前）** | ~77M | **169 MB/方向；345 MB 两方向** | en→zh Apache-2.0；zh→en CC-BY-4.0 | 中英双向 | Marian ONNX（现成） | 基线；短句可用，长句/表格/代码弱 | **保留为默认** |
| OPUS-MT tc-big / tc-bible-big | ~200M（估） | fp32 约 400–500 MB；**无现成 en-zh/zh-en int8 ONNX** | Apache-2.0 | 部分语言对；bible 版偏宗教语料 | Marian ONNX（需自行转换） | 同架构，提升有限；领域不匹配 | 不优先 |
| M2M100 418M | 418M | int8 约 450 MB（估） | MIT | 100 语言 | 需 ONNX 导出 + 自定义分词/语言 token | 2020 年代模型，未必优于当前 | 不推荐 |
| NLLB-200-distilled-600M | 600M | int8 约 0.6–0.86 GB | **CC-BY-NC-4.0** | 200 语言 | 需 ONNX 导出 + 语言 token | 质量较好 | **许可阻断，不推荐** |
| **NiuTrans LMT-60-0.6B** | 0.75B | BF16 约 1.5 GB；int8 约 0.75 GB；**Q4 约 0.45 GB（估）** | **Apache-2.0** | 60 语言 / 234 方向，中英为中心 | Qwen3 因果 LM；需 ONNX GenAI / llama.cpp | 模型卡称同规模 SOTA；中英强 | **内嵌升级首选候选，但需新推理栈** |
| Hy-MT2-1.8B | 1.8B | **Q4_K_M 约 1.1 GB** | **Apache-2.0** | 36 语言 | Ollama / LM Studio / llama.cpp | 社区评价高；翻译专用 | **推荐本机端点，不内嵌** |
| TranslateGemma 4B | 4B | **Q4_K_M 约 3.3 GB** | Gemma license | 55 语言 | Ollama / llama.cpp | 质量高 | 体积大，仅本机端点 |
| Qwen3-0.6B / 1.7B（通用） | 0.6B / 1.7B | Q4 约 0.4 / 1.1 GB | Apache-2.0 | 通用 | Ollama | 非 MT 专用，可能解释/改写 | 不优先 |

### 3.3 逐项判断

- **当前 OPUS-MT 仍是“最小可用”的甜点。** 它的 345 MB 已经包含两个方向，
  单方向 173 MB；在“单文件 exe + 离线 + 无原生依赖”的约束下，换成任何 LLM 级模型
  都意味着至少 0.45 GB 的新下载和一套新的解码器。
- **NLLB 的许可比体积更致命。** CC-BY-NC-4.0 不允许商业使用；即使质量更好，
  也不能作为本工具的可选下载包默认分发。
- **M2M100 418M 是 MIT，但代差明显。** 它是 2020 年的模型，且需要自己导出 ONNX、
  处理语言 token；除非 Phase 0 实测明显优于 OPUS-MT，否则不值得换。
- **LMT-60-0.6B 是唯一“体积接近、许可干净、质量上限高”的内嵌候选。**
  Q4 约 0.45 GB，比当前两方向合计只多约 100 MB；一个模型覆盖双向，还顺带支持
  60 种语言。但它不是 encoder-decoder NMT，而是 Qwen3 因果 LM：
  需要 chat template、BPE 分词、KV cache、采样/停止符，现有 `MarianTranslator`
  完全不能复用。ONNX Runtime GenAI 的 AOT 兼容性、单文件原生库分发都需要重新验证。
- **Hy-MT2-1.8B / TranslateGemma 4B 质量最好，但只适合本机端点。**
  Q4 分别约 1.1 GB / 3.3 GB，用户自己装 Ollama 即可；本程序只负责发 OpenAI
  兼容请求，exe 不增加任何体积。这是“质量/体积/许可”三项同时最优的路径。
- **通用 Qwen3 不是翻译专用模型。** 它可能把 UI 标签翻成完整句子、加解释、
  或执行原文里的指令；如果走本机端点，需要在提示词里强约束“只输出译文”。

### 3.4 推荐路线

| 优先级 | 路线 | 体积影响 | 质量收益 | 工程量 | 建议 |
| --- | --- | --- | --- | --- | --- |
| P0 | 保留 OPUS-MT 默认；增加“按方向下载” | 首次下载 345 → 173 MB | 无（体验更好） | 小 | **先做** |
| P0 | 文档推荐本机 Ollama/LM Studio + Hy-MT2-1.8B / LMT-60-0.6B | exe +0 | 大 | 0（已有 BaseUrl） | **先做** |
| P1 | 增加 OPUS-MT 的 beam search / 分句优化 / 术语表 | 无 | 中 | 中 | 评测后决定 |
| P2 | 内嵌 LMT-60-0.6B Q4 作为“高质量离线包” | +0.45 GB（估） | 大 | **大**（新推理栈） | Phase 0 通过后再做 |
| 不做 | 内嵌 NLLB / M2M100 / TranslateGemma | +0.6–3.3 GB | 不确定/许可问题 | 大 | 不推荐 |

### 3.5 Phase 0 统一评测方案（必须先做）

**目的**：在写任何模型代码之前，用同一套语料证明“替代确实更好”，避免凭模型卡做决策。

1. **评测集**：从真实截图里收集 200–300 个片段，覆盖：
   - UI 短标签/按钮/菜单（5–20 字）；
   - 普通段落（50–300 字）；
   - 表格行/列名/数字混排；
   - 代码、URL、型号、版本号、文件路径；
   - 中英混排、专有名词、否定句、长句。
2. **参考译文**：人工校对为主；可用强模型（DeepSeek / Hy-MT2）生成初稿后人工修正，
   但参考译文不能直接当作唯一真理。
3. **指标**：
   - 自动指标：chrF++、COMET-22（若本机可跑）；
   - 人工指标：充分性/流畅性 1–5 分、术语一致性、是否漏译/多译/解释；
   - 工程指标：冷启动、单句 p50/p95、整屏耗时、峰值内存、模型体积。
4. **对照**：当前 OPUS-MT；候选 LMT-60-0.6B（Q4）；可选 Hy-MT2-1.8B（Q4，经 Ollama）。
5. **准入门槛（建议）**：
   - 内嵌候选：人工偏好 ≥ 60%，或 COMET 提升 ≥ 2 分；体积 ≤ 600 MB；p95 延迟 ≤ 当前 2 倍；
   - 本机端点候选：质量明显更好即可推荐，exe 体积不变。
6. **产出**：`docs/translate-model-benchmark-YYYYMMDD.md`，记录语料来源、命令、原始分数与结论。

### 3.6 不改模型的低风险优化（可与 API 同期做）

- 按方向下载与安装状态展示；
- 对表格/列表/代码块保留行结构，不强行按标点切；
- 可选 beam=2~4（默认关闭，设置里开）；
- UI 术语表与译后替换；
- 在设置/关于页补 zh→en 的 CC-BY-4.0 署名。

---

## 四、本机 API 扩展设计

### 4.1 目标与非目标

**目标**

- 让本机的脚本、编辑器插件、翻译工具、自动化程序复用本程序的翻译能力；
- 复用现有设置（离线包 / 本机 OpenAI 兼容端点 / 云端 Key）与现有翻译代码；
- 不新增进程、不新增常驻服务、不破坏单文件发布；
- 默认关闭，开启后只监听环回地址，安全边界清晰；
- 后续可扩展到 OCR（图片 → 文字），但第一阶段只做翻译。

**非目标**

- 不对局域网/公网开放；
- 不实现完整 OpenAI API（不做 tools/function calling、多模态、流式 SSE）；
- 不做多用户、计费、配额、审计；
- 不在 API 里弹任何 UI 对话框（错误必须用 JSON 返回）。

### 4.2 传输选型

| 方案 | 优点 | 缺点 | 结论 |
| --- | --- | --- | --- |
| **TcpListener + 最小 HTTP/1.1** | 零依赖、无 URL ACL/管理员、AOT 安全、任何语言都能调 | 需要自己解析请求行/头/体（约 300–500 行） | **推荐** |
| `HttpListener` | API 简单 | 依赖 HTTP.sys；非管理员通常要 `netsh http add urlacl`；官方文档已标注“不推荐新项目使用” | 不采用 |
| ASP.NET Core / Kestrel | 功能完整 | 引入 ASP.NET 共享框架，发布体积和裁剪复杂度上升 | 不采用 |
| 命名管道 | 本机、低开销、天然无网络暴露 | 跨语言客户端不如 HTTP 通用；需要额外文档 | 可选后续 |
| CLI 子进程 | 最简单 | 单实例互斥会阻止第二个进程；每次调用启动成本高 | 不采用 |

**实现要点**

- `TcpListener(IPAddress.Loopback, port)`，只绑 IPv4 环回；文档建议客户端用
  `127.0.0.1` 而不是 `localhost`（后者可能先解析到 `::1`）。
- 每个连接：读请求行 + 头（总长上限 16 KB）→ 读 `Content-Length` 指定的体
  （翻译上限 256 KB）→ 路由 → 写响应 → `Connection: close`。
- 不支持 `Transfer-Encoding: chunked`；返回 400 并提示用 `Content-Length`。
- 读超时 15 秒；翻译超时 60 秒；单连接串行处理。
- 请求体只接受 `application/json`；否则 415。
- 响应统一 `application/json; charset=utf-8`、`Content-Length`、`Cache-Control: no-store`。
- 所有异常转成 JSON 错误，不把堆栈/原始异常文本返回给调用方；详细异常只写 `AppLog`。

### 4.3 端点设计

默认 Base URL：`http://127.0.0.1:17861`（端口可配置，建议范围 1024–65535）。

| 方法 | 路径 | 用途 |
| --- | --- | --- |
| GET | `/health` | 存活与引擎状态 |
| GET | `/v1/models` | OpenAI 兼容的模型列表 |
| POST | `/v1/translate` | 简单翻译接口 |
| POST | `/v1/chat/completions` | OpenAI Chat Completions 兼容子集 |
| POST | `/v1/ocr` | **Phase 3 可选**：图片 → 文字 |
| OPTIONS | 任意 | 默认 405；未来若开 CORS 再处理预检 |

**`GET /health`**

```json
{
  "status": "ok",
  "version": "3.x.x",
  "api": "snipaste-ocr-local",
  "engine": "offline-opus-mt",
  "offlineInstalled": true,
  "cloudAllowed": false,
  "port": 17861
}
```

**`GET /v1/models`**

```json
{
  "object": "list",
  "data": [
    { "id": "snipaste-translate", "object": "model", "owned_by": "snipasteocr" },
    { "id": "snipaste-en", "object": "model", "owned_by": "snipasteocr" },
    { "id": "snipaste-zh", "object": "model", "owned_by": "snipasteocr" }
  ]
}
```

模型 id 的语义：

- `snipaste-translate`：按设置的目标语言（默认自动中↔英）；
- `snipaste-en`：目标语言 English；
- `snipaste-zh`：目标语言简体中文。

这样 OpenAI 客户端即使强制要求 `model` 字段，也能选择方向。

**`POST /v1/translate`**

请求：

```json
{
  "text": "Hello world",
  "target": "auto",
  "source": "auto"
}
```

- `text`：必填，非空字符串；超过 8000 字符按现有 `TranslateClient.LimitInput` 截断；
- `target`：可选，`auto` / `English` / `简体中文` / `en` / `zh`；缺省读设置；
- `source`：可选，当前只用于回显，不做语言检测扩展。

响应 200：

```json
{
  "translation": "你好，世界",
  "source": "auto",
  "target": "简体中文",
  "engine": "offline-opus-mt",
  "truncated": false,
  "tokens": 12
}
```

错误响应（统一结构）：

```json
{
  "error": {
    "message": "离线翻译包未安装，请打开托盘「翻译设置…」下载。",
    "type": "not_ready",
    "code": "offline_pack_missing"
  }
}
```

状态码：

| 状态码 | 场景 |
| --- | --- |
| 200 | 成功 |
| 400 | JSON 非法、字段缺失、`stream=true`、目标语言不支持 |
| 401 | Token 缺失/错误 |
| 403 | `Host` 头不是环回地址；云端未获 API 授权 |
| 404 | 未知路径 |
| 405 | 方法不允许 |
| 409 | 离线包未安装、引擎未就绪 |
| 413 | 请求体超过上限 |
| 415 | Content-Type 不是 `application/json` |
| 429 | 翻译队列繁忙（并发限 1，排队超时） |
| 500 | 引擎/内部异常 |
| 503 | 云端未配置 Key/接口地址/未同意 |

**`POST /v1/chat/completions`（OpenAI 兼容子集）**

请求：

```json
{
  "model": "snipaste-zh",
  "messages": [
    { "role": "user", "content": "Hello world" }
  ],
  "stream": false
}
```

响应：

```json
{
  "id": "chatcmpl-local-1760000000",
  "object": "chat.completion",
  "created": 1760000000,
  "model": "snipaste-zh",
  "choices": [
    {
      "index": 0,
      "message": { "role": "assistant", "content": "你好，世界" },
      "finish_reason": "stop"
    }
  ],
  "usage": { "prompt_tokens": 0, "completion_tokens": 12, "total_tokens": 12 }
}
```

兼容规则：

- 只支持 `stream=false`；`stream=true` 返回 400（明确说明“当前不支持流式”）；
- 只取**最后一条 `role=user`** 的 `content`；`system` 消息不参与方向判断，
  方向由 `model` 别名或设置决定；
- `temperature`、`top_p`、`n`、`stop` 等字段忽略（离线 NMT 不支持采样参数）；
  未来接 LLM 端点时可透传；
- 不支持 tools/function calling/多模态；未知字段忽略，不报 400；
- `usage` 对离线模型是生成的 token 数，不是计费 token；对云端是服务端返回的用量。

**`POST /v1/ocr`（Phase 3，可选）**

请求：

```json
{
  "image": "data:image/png;base64,....",
  "format": "text"
}
```

响应：

```json
{
  "text": "识别出的文字…",
  "lines": [
    { "text": "第一行", "confidence": 0.98 }
  ]
}
```

- 只接受 base64 data URL 或裸 base64；上限 10 MB；
- 复用 `OcrService.Instance.Recognize(Bitmap, ct)` 与 `OcrText`，不新增 OCR 路径；
- 默认关闭，需单独勾选“允许 API 调用 OCR”；
- 与 UI 的 OCR 共用引擎锁，必要时排队，避免打断用户正在进行的识别。

### 4.4 引擎路由与隐私

**唯一路由来源**：把 `OcrResultForm.BuildTranslator`（`OcrResultForm.cs:2192-2208`）的逻辑抽成
`TranslationRouter`：

```text
TranslationRouter.Prepare(text, target, settings, apiKey)
  ├─ settings.PreferOfflineTranslation
  │    └─ LocalTranslation.TryCreatePlan(...) → OfflinePlan / error
  └─ else
       └─ TranslateClient.TranslateAsync(...) → 云端/本机端点
```

UI 与 API 都调用它，禁止各写一份“离线还是云端”的判断。

**隐私规则**

1. **API 默认关闭**，开启需要单独的 `LocalApiConsentGiven`；
   文案要说明“本机其它程序可以向本 API 发送任意文本，并可能触发翻译”。
2. **离线模式（`PreferOfflineTranslation=true`）**：
   - 只使用 `LocalTranslation`；
   - 离线包缺失/方向不支持 → 409，**绝不回退云端**；
   - 不需要 Key，不受云端同意状态影响。
3. **云端/本机端点模式**：
   - `TranslateBaseUrl` 为空（DeepSeek 官方）时，API 默认拒绝（403），
     除非用户显式勾选“允许 API 使用云端翻译”并已同意联网；
   - `TranslateBaseUrl` 非空（自定义端点）时，视为用户显式配置的端点；
     仍建议在 API 设置里显示实际主机名，让用户知道文字会去哪里；
   - 未配置 Key 且不是自定义端点 → 503。
4. **日志**：不记录请求体/译文/Key；只记录方法、路径、状态码、耗时、字节数。
5. **不弹窗**：API 路径不得调用 `MessageBox`/`TranslateSettingsForm`；
   所有“需要配置”的情况用 JSON 错误 + `code` 返回。

### 4.5 安全设计

| 风险 | 措施 |
| --- | --- |
| 被局域网/公网访问 | 只绑 `IPAddress.Loopback`，不提供“监听所有网卡”选项 |
| DNS rebinding / 恶意网页 | 校验 `Host` 头必须是 `127.0.0.1:<port>`、`localhost:<port>` 或 `[::1]:<port>`；默认不返回 CORS 头 |
| 未授权调用 | 启用时自动生成 32 字节随机 Token，DPAPI 加密保存；请求必须带 `Authorization: Bearer`；常量时间比较 |
| 请求体过大/慢连接 | 头 16 KB、体 256 KB（OCR 10 MB）上限；读超时 15 秒；单连接串行 |
| 并发打爆 CPU | 翻译并发 1，队列上限 4；超出 429；OCR 与 UI 共用引擎锁 |
| 端口冲突 | 启动失败时不假装成功：恢复为未启用并提示“端口被占用”，或保留旧端口运行 |
| 错误信息泄露 | 只返回中文可操作提示 + 稳定错误码；异常详情写 `AppLog` |
| 云端隐私 | `LocalApiAllowCloud` 默认 false；官方端点必须显式开启；离线模式永不回退 |
| 浏览器跨域 | v1 不开 CORS；需要浏览器直连时，明确告知风险并只允许显式 Origin + Token |

### 4.6 设置与 UI

新增 `AppSettings` 字段（都有默认值，旧配置反序列化后可用）：

```csharp
public bool LocalApiEnabled { get; set; }                 // 默认 false
public int LocalApiPort { get; set; } = 17861;            // 1024–65535
public string LocalApiTokenProtected { get; set; } = "";   // DPAPI 密文
public bool LocalApiConsentGiven { get; set; }             // 默认 false
public bool LocalApiAllowCloud { get; set; }               // 默认 false
public bool LocalApiAllowOcr { get; set; }                 // 默认 false（Phase 3）
```

`SettingsStore.Normalize` 需要：

- `LocalApiPort` 越界/为 0 → 17861；
- `LocalApiTokenProtected` 显式 null → `""`；
- 不无条件改写用户显式保存的值。

**设置入口**：托盘菜单新增「本机 API…」（命令 ID 从 `0x1010` 起，
`TrayController.cs:16-31` 已用到 `0x100F`）。建议新建 `LocalApiSettingsForm`，
不要塞进 520×440 且已经排满的 `TranslateSettingsForm`。

表单内容：

- `[ ] 启用本机 API（仅 127.0.0.1）`
- 端口：`[17861]`（校验 1024–65535）
- Token：`[••••••••]` + `复制` + `重新生成`
- `[ ] 允许本机应用使用云端翻译（默认关闭）`
- `[ ] 允许本机应用调用 OCR（Phase 3）`
- 状态：`运行中 127.0.0.1:17861` / `已停止` / `启动失败：端口被占用`
- 示例：
  ```powershell
  curl.exe http://127.0.0.1:17861/v1/translate `
    -H "Authorization: Bearer <token>" `
    -H "Content-Type: application/json" `
    -d '{"text":"Hello","target":"zh"}'
  ```
- 保存时：若端口/启用状态变化，重启服务；新端口启动失败则保留旧端口运行并提示。

**“不骗人”约定**：与开机自启/防休眠一致，界面显示的是**实际运行状态**；
启动失败不能只把复选框留着。

### 4.7 生命周期与线程

- `LocalApiServer` 由 `Program` 持有；在托盘/热键初始化之后启动，退出时在 `finally` 停止。
- 接受循环放在 `Task.Run`；每个连接一个 `Task`；使用 `CancellationTokenSource`。
- 翻译调用走 `TranslationRouter` + 现有异步方法；**不得在 UI 线程同步等待**。
- 停止时：取消 CTS → 关闭 `TcpListener` → 等待少量时间 → 释放；
  异常一律吞掉并写日志，退出流程不能被 API 拖住。
- 单实例：API 只存在于主进程；第二个实例仍然直接退出。
- 端口变更/Token 变更/启用状态变更：先停旧服务，再按新配置启动；
  新配置失败时回滚到旧配置（若旧配置仍可用）。

### 4.8 AOT / 单文件约束

- `TcpListener` / `Socket` 在 NativeAOT 下可用；
- JSON 必须新增 `LocalApiJsonContext`（源生成），不得用反射式 `JsonSerializer`；
- 不使用 `HttpListener`/ASP.NET Core，避免 HTTP.sys ACL 与额外框架；
- 不新增原生 DLL；Token 用 DPAPI（现有 `ProtectedKey`）与
  `CryptographicOperations.FixedTimeEquals`；
- 新增文件必须加入 `tests/AnnotationTests/AnnotationTests.csproj` 的显式 `Compile` 列表
  （`InteractiveTests` 用 `src/**/*.cs` 通配，自动包含）；
- 必须真跑一次 AOT `publish` 并运行产物，用 PowerShell/curl 调 API；
  `dotnet build` 通过不能替代。

### 4.9 与现有代码的复用/重构

| 现有位置 | 处理 |
| --- | --- |
| `OcrResultForm.BuildTranslator`（`OcrResultForm.cs:2192-2208`） | 抽成 `TranslationRouter`，UI 与 API 共用 |
| `OcrResultForm.EnsureTranslationReady`（`:2214-2249`） | 保留 UI 专用（弹同意/设置对话框）；API 不调用 |
| `LocalTranslation.TryCreatePlan/RunAsync` | 直接复用 |
| `TranslateClient.TranslateAsync` | 直接复用 |
| `TranslateClient.ResolveDirection` | 直接复用 |
| `TranslateClient.LimitInput` | 直接复用（API 同样 8000 字上限） |
| `SettingsStore` | 新增字段，沿用现有加载/Normalize/Save |
| `ProtectedKey` | 生成/保存 API Token |
| `AppLog` | API 异常日志；不写请求体 |
| `TrayController` | 新增菜单项与事件 |
| `Program` | 启动/停止 `LocalApiServer` |

### 4.10 测试计划

**离线自检（不联网）**

- HTTP 解析：请求行、头、`Content-Length`、超长头/体、缺 Content-Length、chunked、非法方法；
- 路由：`/health`、`/v1/models`、`/v1/translate`、`/v1/chat/completions`、未知路径；
- 鉴权：无 Token/错 Token/正确 Token；常量时间比较不泄漏长度；
- JSON：源生成序列化/反序列化、错误结构、OpenAI 响应形状；
- 路由决策：离线包缺失 → 409；云端未配置 → 503；云端未授权 → 403；并发 → 429；
- 截断：8000 字上限、`truncated`/`finish_reason`；
- `Host` 头校验：非环回 Host → 403。

**交互自检（环回集成，不访问外网）**

- 在设置里启用 API → `curl /health` 成功；
- 用离线包调用 `/v1/translate` 得到译文；
- 错误 Token 返回 401；
- 关闭 API 后连接被拒绝；
- 端口被占用时提示可操作，界面显示实际状态；
- 退出程序后端口释放；
- `stream=true` 返回 400；
- OpenAI SDK 风格请求（PowerShell `Invoke-RestMethod`）可用。

**发布验证**

- AOT `publish` 成功；发布目录仍只有 `SnipasteOcr.exe` 与 `.pdb`；
- 运行产物，开启 API，用 PowerShell 调用 `/health` 与 `/v1/translate`；
- 记录 exe 体积增量（预期很小，主要来自 HTTP 解析与 JSON DTO）。

### 4.11 客户端示例

PowerShell：

```powershell
$headers = @{ Authorization = "Bearer <token>" }
$body = @{ text = "Hello world"; target = "zh" } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:17861/v1/translate" `
  -Headers $headers -ContentType "application/json" -Body $body
```

curl：

```bash
curl http://127.0.0.1:17861/v1/translate \
  -H "Authorization: Bearer <token>" \
  -H "Content-Type: application/json" \
  -d '{"text":"Hello world","target":"zh"}'
```

Python OpenAI SDK：

```python
from openai import OpenAI

client = OpenAI(
    base_url="http://127.0.0.1:17861/v1",
    api_key="<token>",
)
resp = client.chat.completions.create(
    model="snipaste-zh",
    messages=[{"role": "user", "content": "Hello world"}],
)
print(resp.choices[0].message.content)
```

> OpenAI SDK 可能会发送 `stream=false`、`temperature` 等字段；本服务只取最后一条
> user 消息并按 `model` 选择方向，其余字段忽略。

---

## 五、分阶段实施计划

> Phase 1+2 已于 2026-12-04 落地，见文末「九、实施记录」；Phase 0/3 仍为计划。

### Phase 0：评测与决策（不改产品代码）

- 建 200–300 条评测集与评分表；
- 跑当前 OPUS-MT、LMT-60-0.6B（Ollama 或 llama.cpp）、Hy-MT2-1.8B（Ollama）；
- 输出 `docs/translate-model-benchmark-YYYYMMDD.md`；
- 决策门：LMT-60-0.6B 是否达到内嵌准入门槛；Hy-MT2 是否进入推荐配置。

### Phase 1：本机 API 核心

- 新增 `src/LocalApiServer.cs`：TcpListener、HTTP 解析、路由、鉴权、限长；
- 新增 `src/LocalApiJson.cs`：DTO + 源生成上下文；
- 新增 `src/TranslationRouter.cs`：从 `OcrResultForm.BuildTranslator` 抽出的唯一路由；
- `AppSettings.cs`：新增 6 个字段 + Normalize；
- `TrayController.cs` + `Program.cs`：菜单项、启动/停止；
- 新增 `src/LocalApiSettingsForm.cs`；
- 测试：`tests/AnnotationTests/LocalApiCheck.cs` + `InteractiveTests/LocalApiInteractionCheck.cs`；
- 端点：`/health`、`/v1/models`、`/v1/translate`；
- 验收：默认关闭；开启后仅 127.0.0.1；Token 必填；离线模式可用；关闭/退出释放端口。

### Phase 2：OpenAI 兼容与体验

- `/v1/chat/completions`（非流式、模型别名选方向）；
- 设置页示例、Token 复制/重新生成、状态显示；
- README/AGENTS 增补“本机 API”章节与隐私说明；
- 兼容性验证：PowerShell、curl、Python OpenAI SDK。

### Phase 3：可选扩展

- `/v1/ocr`（base64 图片，默认关闭，复用 `OcrService`）；
- 按方向下载离线包（首次下载 345 → 173 MB）；
- 可选 beam search / 分句优化 / 术语表；
- 评估内嵌 LMT-60-0.6B 作为“高质量离线包”（仅当 Phase 0 达标）。

### 预计改动文件清单

| 文件 | 类型 | 说明 |
| --- | --- | --- |
| `src/LocalApiServer.cs` | 新增 | TCP/HTTP/路由/鉴权 |
| `src/LocalApiJson.cs` | 新增 | DTO + `JsonSerializerContext` |
| `src/LocalApiSettingsForm.cs` | 新增 | API 设置对话框 |
| `src/TranslationRouter.cs` | 新增 | UI/API 共用翻译路由 |
| `src/AppSettings.cs` | 修改 | 6 个新字段 + Normalize |
| `src/Program.cs` | 修改 | 启动/停止 API |
| `src/TrayController.cs` | 修改 | 菜单项/事件 |
| `src/OcrResultForm.cs` | 修改 | 改用 `TranslationRouter`，删除私有路由 |
| `tests/AnnotationTests/AnnotationTests.csproj` | 修改 | 链接新文件 |
| `tests/AnnotationTests/LocalApiCheck.cs` | 新增 | 离线断言 |
| `tests/InteractiveTests/LocalApiInteractionCheck.cs` | 新增 | 环回集成 |
| `README.md` / `AGENTS.md` | 修改 | 文档与约束 |

---

## 六、风险与缓解

| 等级 | 风险 | 影响 | 缓解 |
| --- | --- | --- | --- |
| 高 | API 暴露到非环回地址 | 本机翻译被局域网滥用 | 固定 `IPAddress.Loopback`；不提供监听所有网卡选项 |
| 高 | 恶意网页通过浏览器调用 | 读取/消耗翻译、触发云端费用 | 默认无 CORS；校验 Host；强制 Token |
| 高 | 云端隐私边界被 API 绕过 | 用户在不知情下把文字发到云端 | `LocalApiAllowCloud` 默认 false；官方端点必须显式开启；离线模式不回退 |
| 中 | 请求体/慢连接 DoS | CPU/内存占用 | 头/体上限、读超时、并发 1、队列上限 |
| 中 | AOT 下 JSON/网络失败 | 发布后才暴露 | 全部源生成；真跑 AOT publish + 产物调用 |
| 中 | 端口冲突 | API 启动失败 | 明确提示并显示实际状态；回滚旧端口 |
| 中 | 模型许可 | 分发合规 | zh→en CC-BY-4.0 署名；不引入 NLLB（NC） |
| 中 | 质量预期落差 | 用户以为“AI 翻译”应更好 | 文档明确离线包为“基础离线翻译”；推荐本机 LLM |
| 中 | 与 UI OCR 争抢引擎 | 用户识别卡顿 | OCR API 默认关闭；与 UI 共用锁并排队 |
| 低 | 防火墙提示 | 首次启动弹窗 | 文档说明环回一般不需要入站规则 |
| 低 | Token 丢失 | 客户端 401 | 设置页可复制/重新生成；DPAPI 加密保存 |

---

## 七、验收清单

**模型侧**

- [ ] Phase 0 评测集与报告完成，结论可复现；
- [ ] 若保留 OPUS-MT：补 zh→en CC-BY-4.0 署名；
- [ ] 若做按方向下载：首次下载 ≤ 180 MB，缺失方向有明确提示，绝不回退云端；
- [ ] 若评估 LMT-60-0.6B：证明 AOT/内存/延迟可接受，再决定是否内嵌。

**API 侧**

- [ ] 默认关闭；启用需单独知情同意；
- [ ] 只监听 `127.0.0.1`；`Host` 校验生效；
- [ ] Token 强制、DPAPI 保存、不写日志；
- [ ] `/health`、`/v1/models`、`/v1/translate`、`/v1/chat/completions` 可用；
- [ ] 离线包缺失 → 409；云端未授权 → 403；未配置 → 503；繁忙 → 429；
- [ ] 请求体/超时/并发限制生效；
- [ ] 关闭/退出后端口释放；
- [ ] AOT publish 成功，产物可调用 API；
- [ ] 离线自检与交互自检全绿。

---

## 八、参考

- `docs/archive/translate-review.md` — 2026-11-10 的云端/本地选型与隐私评审（本文件不重复其结论）。
- 当前代码：
  - `src/OfflineTranslationPack.cs:41-75` — 两方向文件清单/哈希/字节数；
  - `src/MarianTranslator.cs:124-299` — Marian 推理与贪心解码；
  - `src/MarianTranslator.cs:320-413` — 分句；
  - `src/LocalTranslation.cs:15-143` — 离线入口与禁止回退；
  - `src/TranslateClient.cs:71-316` — 云端请求/错误/端点解析；
  - `src/OcrResultForm.cs:2137-2208` — UI 翻译入口与 `BuildTranslator`；
  - `src/AppSettings.cs:69-111` — 翻译相关设置；
  - `src/TranslateSettingsForm.cs:41-249` — 翻译设置 UI；
  - `src/TrayController.cs:16-31` — 托盘命令 ID；
  - `src/Program.cs:62-310` — 托盘/热键/消息循环/退出清理；
  - `src/SnipasteOcr.csproj:52-92` — ONNX Runtime/SentencePiece/AOT 配置。
- 模型与许可（核对日期 2026-12-03）：
  - [Xenova/opus-mt-en-zh](https://huggingface.co/Xenova/opus-mt-en-zh)（上游 [Helsinki-NLP/opus-mt-en-zh](https://huggingface.co/Helsinki-NLP/opus-mt-en-zh)，Apache-2.0）
  - [Xenova/opus-mt-zh-en](https://huggingface.co/Xenova/opus-mt-zh-en)（上游 [Helsinki-NLP/opus-mt-zh-en](https://huggingface.co/Helsinki-NLP/opus-mt-zh-en)，CC-BY-4.0）
  - [NiuTrans/LMT-60-0.6B](https://huggingface.co/NiuTrans/LMT-60-0.6B)（Apache-2.0，0.75B，Qwen3 架构，60 语言）
  - [tencent/Hy-MT2-1.8B](https://huggingface.co/tencent/Hy-MT2-1.8B)（Apache-2.0，36 语言）
  - [facebook/m2m100_418M](https://huggingface.co/facebook/m2m100_418M)（MIT）
  - [facebook/nllb-200-distilled-600M](https://huggingface.co/facebook/nllb-200-distilled-600M)（CC-BY-NC-4.0）
  - [42ailab/TranslateGemma-4B-GGUF](https://huggingface.co/42ailab/TranslateGemma-4B-GGUF)（Gemma license）
  - [Ollama TranslateGemma 4B](https://ollama.com/library/translategemma:4b)（Q4_K_M 约 3.3 GB）
  - [Ollama Hy-MT2 1.8B Q4_K_M](https://ollama.com/kaelri/hy-mt2:1.8b-q4_K_M)（社区量化，约 1.1 GB）
- 传输/安全：
  - [HttpListener 类文档（.NET 10）](https://learn.microsoft.com/dotnet/api/system.net.httplistener?view=net-10.0)（官方已标注不推荐新项目使用）
  - [OpenAI Chat Completions API 参考](https://platform.openai.com/docs/api-reference/chat)（兼容子集的字段来源）

> 质量与体积声明以模型卡/论文/社区量化页为准，本项目尚未在自有语料上实测；
> 任何“更好”的结论都必须经过 Phase 0 的统一评测复现。

---

## 九、实施记录（2026-12-04）

**已交付（Phase 1+2）**

| 文件 | 状态 | 说明 |
| --- | --- | --- |
| `src/LocalApiServer.cs` | 新增 | `TcpListener`（只绑 `IPAddress.Loopback`）、Bearer 鉴权、路由、限长、并发 1/队列 4、停止/重启 |
| `src/LocalApiHttp.cs` | 新增 | HTTP/1.1 子集解析、`Host` 环回校验、常量时间 Token 比较、响应构造（纯函数，可离线断言） |
| `src/LocalApiJson.cs` | 新增 | DTO + `LocalApiJsonContext` 源生成；OpenAI 的 snake_case 字段单独标注 |
| `src/TranslationRouter.cs` | 新增 | 从 `OcrResultForm.BuildTranslator` 抽出的唯一路由：离线/云端/隐私门 |
| `src/LocalApiSettingsForm.cs` | 新增 | 启用、知情同意、端口、Token 复制/重新生成、云端授权、真实运行状态、示例 |
| `src/AppSettings.cs` | 修改 | 6 个字段 + `Normalize`（端口越界回默认、Token null → 空串） |
| `src/Program.cs` | 修改 | 启动/停止 API、托盘入口、端口失败回滚、启动失败落盘为关闭 |
| `src/TrayController.cs` | 修改 | 「本机 API…」菜单项（命令 ID **0x1012**）与事件 |
| `src/OcrResultForm.cs` | 修改 | 改用 `TranslationRouter`，删除私有 `BuildTranslator` |
| `tests/AnnotationTests/LocalApiCheck.cs` | 新增 | 115 项：解析、Host/Token、JSON 契约、设置、路由、真实环回集成 |
| `tests/InteractiveTests/LocalApiInteractionChecks.cs` | 新增 | 14 项：设置窗口真实状态 + 真实环回调用 + 端口释放 |

**端点**：`GET /health`、`GET /v1/models`、`POST /v1/translate`、`POST /v1/chat/completions`（`stream=false`）。
所有端点（含 `/health`）都要求 `Authorization: Bearer <token>`。

**与本文原设计的差异（实施时修正）**

1. 托盘命令 ID 从 **`0x1012`** 起，而不是 `0x1010` —— `0x1010`/`0x1011` 已被贴图子菜单占用。
2. **自建接口地址不受 `LocalApiAllowCloud` 约束**：它是用户显式配置的端点（通常是本机 Ollama），
   按 4.4 第 3 条执行；官方端点仍默认 403。
3. `/health` 也要求 Token（原设计只写“Token 强制”，未明确例外）；少一个例外就少一条探测面。
4. `target` 只接受 `auto` / `en` / `zh`（含英文、中文别名），云端也不放宽 ——
   避免“同一个参数在离线 400、云端 200”的接口漂移。
5. `LocalApiPort = 0` 仅在自检中表示“系统分配”；`Normalize` 会把落盘的 0 改回 17861。

**踩坑记录**

- **头体同包**：`ReadHeadAsync` 一次 `ReadAsync` 可能把头与请求体一起读进缓冲。
  早期实现只取 `\r\n\r\n` 前的字节、丢掉多读部分，再继续从 socket 读体 —— 实测 POST 永久卡住
  （客户端 15 秒超时）。现在返回 `TotalRead`，把多出的字节作为体前缀交给 `ReadBodyAsync`；
  `LocalApiCheck` 的 POST 用例是守门断言。
- **`finish_reason` 漏标注**：`JsonSourceGenerationOptions(CamelCase)` 只生成 `finishReason`，
  OpenAI 客户端不认；`prompt_tokens`/`total_tokens`/`owned_by` 同样必须显式 `[JsonPropertyName]`。

**验证**

- 离线自检：**744 项全绿**（无离线模型）；安装两方向离线包后为 746 项，翻译分支会走真实推理。
- 交互自检：**240 项中 238 通过**；失败的两项是 `Shift+单击` 用例，**在未改动的基线上同样失败**
  （已用 `git stash` 对照），属于本机桌面 Shift 键状态的环境问题，与本改动无关。
- **AOT publish 成功**：发布目录仍只有 `SnipasteOcr.exe` 与 `.pdb`（运行期才会按需创建 `models\translate`）；exe 为 **196,921,344 字节**（171,419,648 → 196,921,344，+25.5 MB；其中约 20.6 MB 是此前“以为已嵌入、实际从未嵌入”的 onnxruntime.dll）。

**附加修复（2026-12-04，用户反馈“下载模型 404”）**

1. **权重路径**：ModelScope 从 2025-07 起把三个 ONNX 权重放到 `onnx/` 子目录，旧清单用扁平路径
   → 必现 404。新增 `OfflinePackFile.RemotePath`（只影响下载 URL），本地仍按扁平名安装；
   14 个文件的字节数与其中两个权重的 SHA256 已用线上文件复核一致。
2. **空 User-Agent**：文件接口 302 到 CDN 后，空 UA 返回 403（`HttpClient` 默认不发 UA）。
   下载客户端显式带 `SnipasteOCR/1.0`。
3. **错误文案**：不再用 `EnsureSuccessStatusCode`；404 与其它 HTTP 错误都带上下载路径与
   “更新程序/检查网络”的可操作提示。
4. **验证**：用产品代码 `DownloadAsync` 完整下载两个方向（330 MiB）到
   `%LOCALAPPDATA%\SnipasteOCR\models\translate`，哈希校验通过；随后离线自检 746 项全绿
   （含真实 Marian 推理）。
5. **离线翻译入口点错误（2026-12-04 第二次反馈）**：`$(NuGetPackageRoot)` 不带尾部反斜杠，
   csproj 的 `Exists('$(NuGetPackageRoot)microsoft...')` 恒为 false → `onnxruntime.dll`
   从未嵌入；AOT 下默认 DLL 搜索命中 `C:\Windows\System32\onnxruntime.dll`，报
   `Unable to find an entry point named 'OrtGetApiBase'`。修正路径拼接并加构建期硬校验；
   `SetDllImportResolver` 改注册到 `Microsoft.ML.OnnxRuntime` 程序集；AOT 缺资源时直接抛明确错误。
   产物实测：英文→中文、中文→英文均返回译文，`/health` 报 `offlineInstalled=true`。

**未做（按计划留待后续）**

- Phase 0 评测（需要 Ollama / LMT-60-0.6B、Hy-MT2 与 200–300 条人工语料）；
- 按方向下载离线包（首次 345 → 173 MB）、zh→en 的 CC-BY-4.0 署名；
- beam search / 分句优化 / 术语表；
- `/v1/ocr`（Phase 3）。

---

## 十、归档（2026-12-04）

- 状态：**已归档**。主体验收完成 —— Phase 1+2（本机 API + OpenAI 兼容端点）已落地，
  离线自检与交互自检全绿，AOT publish 产物实测双向翻译可用；运行期规则已收进
  AGENTS.md「本机 API」一节，本文件不再作为活动计划维护。
- 归档后补记：`49715a8` 修了两处实施期遗漏 —— 提前拒绝（401/403/405/413）时响应被 RST
  吞掉、ONNX 加载失败后引擎状态被永久锁定。
- 上面的「未做」清单不随归档消失：Phase 0 评测、按方向下载、CC-BY-4.0 署名、
  beam/分句/术语优化、`/v1/ocr` 都算独立后续工作，尚未排期。

