# Translate

Translate 是为 Microsoft PowerToys 命令面板设计的简体中文与英文互译扩展。打开「翻译」，输入或粘贴一句话，提交后就能查看并复制译文。

**项目状态**　目前为设计方案，翻译引擎待选，尚无可安装版本。

## 从首页到译文

1. **打开翻译。** 扩展只向 PowerToys 首页添加一个「翻译」入口。PowerToys 自带命令和其他扩展仍照常显示。首页搜索其他内容时，Translate 不接收原文进行翻译。
2. **输入原文。** 进入后直接输入或粘贴，支持多行。默认自动选方向，也可以在同一页指定「译成英文」或「译成简体中文」。
3. **提交翻译。** 选择「翻译」才发送请求。打字、拼音选词、粘贴和修改方向都在本机完成。首次使用云引擎且缺少凭据时，提供前往扩展设置的入口。
4. **使用译文。** 结果显示方向、引擎和完整译文。「复制译文」只复制结果，保留段落换行。可以带着原文返回修改或换方向再译，直到离开本次翻译。

## 自动选方向

首版在本机判断原文的主要语言，再明确指定目标语言交给引擎。英文输入的目标固定为**简体中文**。网址、代码标识符、数字和标点不参与主要语言判断。

| 输入示例 | 预期行为 |
| --- | --- |
| `请把会议改到明天。` | 译成英文 |
| `Could we move the meeting to tomorrow?` | 译成简体中文 |
| `这个 API 支持离线模式吗？` | 以中文句子为主，译成英文 |
| `What does 复习 mean?` | 以英文问句为主，译成简体中文 |
| `2026-12-03` 或单独一个网址 | 提示输入待翻译的文字，不消耗额度 |

混排判断可能出错。对两种语言各占一段、方向难定的输入，保留原文，请用户在页内选目标语言。`spring` 这样的单词可以判为英文，但要译成「春天」还是「弹簧」，还得看上下文。用户可以补充完整句子再译。

## 翻译引擎怎么选

下表的额度核对日期为 2026 年 12 月 3 日。首版建议只接入一种，让不同引擎共用同一套输入、结果和复制操作。

| 候选 | 适合的情况 | 需要权衡的地方 |
| --- | --- | --- |
| [百度通用文本翻译](https://fanyi-api.baidu.com/access/0) | 个人使用，愿意申请百度翻译开放平台凭据。标准版每月 5 万字符免费，个人认证后的高级版每月 100 万。 | 标准版每秒 1 次，适合主动提交。两档超额均为 49 元/百万字符，开通时应核对计费设置。 |
| [Azure Translator](https://azure.microsoft.com/en-us/pricing/details/translator/) | 已有 Azure 订阅，或希望有较高的每月免费额度。国际站 F0 每月 200 万字符。 | 需要创建 Translator 资源并选对层级，区域资源还需要配置区域。[接入指南](https://learn.microsoft.com/azure/ai-services/translator/text-translation/quickstart/rest-api) |
| [DeepL API](https://support.deepl.com/hc/en-us/articles/360021200939-DeepL-API-plans) | 想用自己常译的邮件、文档做质量对比，或已有 API 账号。 | 新 Developer 方案提供累计 100 万字符，用完不重置。开通前需核对所在地区的[付费计划可用性](https://support.deepl.com/hc/en-us/articles/360020016339-Countries-and-regions-where-DeepL-paid-plans-are-available)。 |
| [Argos Translate](https://www.argosopentech.com/) | 希望断网可用，或要求原文留在本机。可通过本机运行的 LibreTranslate 接入。 | 需先安装本地服务及[中译英、英译中两个模型](https://data.argosopentech.com/argospm/v1/)。首批样句要同时检查译文质量和本机响应速度。 |

**建议选法**　主要翻译零散句子，可以从百度标准版起步。已有 Azure 订阅，优先试 F0。原文必须留在电脑上，就选本地方案。确定之前，可用相同的十条日常短句、技术报错和中英混排文本对照，重点看术语、简体输出和响应速度。

## 首版需要处理的细节

- **密钥与原文。** 云引擎由使用者配置自己的凭据，密钥放入 Windows 凭据存储。设置中写明原文将发送给哪家服务商。扩展默认不保留翻译历史，日志不含原文、译文或密钥。只有主动复制才写入系统剪贴板，之后由 Windows 剪贴板设置管理。
- **输入法与请求。** 用中文输入法选词、按回车换行时都应能安心编辑。翻译进行中，同一条提交只发一次。修改原文后，只显示与新原文对应的译文。
- **长度与故障。** 提交前按所选服务的单次上限检查长度，超限时保留全文并提示分段。分别提示断网、密钥无效、限流和额度用尽。重试由用户触发，失败后原文仍在，也不会自动转发给第二家服务。

## 开发与验收

1. **先跑通面板交互。** 采用微软官方 C# 扩展模板，让 `TopLevelCommands()` 只返回「翻译」。用原生表单接收多行文本，以按钮提交，通过 `CopyTextCommand` 复制。先用固定示例验证导航、输入法和复制动作。[扩展工作原理](https://learn.microsoft.com/zh-cn/windows/powertoys/command-palette/extensibility-overview) · [表单指南](https://learn.microsoft.com/en-us/windows/powertoys/command-palette/using-form-pages) · [命令示例](https://learn.microsoft.com/zh-cn/windows/powertoys/command-palette/samples)
2. **接入选定的引擎。** 将界面、方向判断和翻译请求分开。用真实引擎验证表中的两个翻译方向和两条混排句，确认译文中的简体字、专业词和换行符合预期。
3. **在 PowerToys 中验收。** 部署并重新加载扩展，检查首页仅新增一项、拼音选词不发请求、重复提交只发一次、复制没有附带界面标签、断网可带原文重试。验收通过后再提供安装包、测试过的 PowerToys 版本和安装说明。[部署指南](https://learn.microsoft.com/zh-cn/windows/powertoys/command-palette/creating-an-extension) · [发布指南](https://learn.microsoft.com/en-us/windows/powertoys/command-palette/publish-extension)
