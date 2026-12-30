# 拾流桌面 UI · 设计基准 1.0

2026-12-16　·　适用于后续 Avalonia 界面开发　·　产品名暂定

**[打开全部效果图](gallery.html)　[体验交互原型](preview.html)　[回到项目首页](../README.md)**

## 下载队列动效

[深色 1280 × 850](screens/parallel-motion.png) · [浅色 900 × 640](screens/parallel-motion-compact.png) · [文件明细](gallery.html#parallel)。桌面回归用两路模拟传输检查 30 秒总速率曲线和分片进度，验收见 Q15–Q17。设置 → 高级设置可在本次运行内减少动效。

## 历史记录批量操作

[桌面效果图](gallery.html#history) · [离线交互原型](history-batch.html) · [操作方案](../docs/history-batch.md) · [验收步骤](acceptance.md#历史记录批量操作)

先搜索或直接进入「批量选择」，按日期、单条或连续范围勾选。支持复制文件路径、移除记录。确认后保留本地文件。桌面回归在独立工作区生成示例，原型只模拟复制。

## 视频优化

[首次安装](preview.html?install=1#v2) · [交互原型](preview.html#v2) · [桌面实拍](gallery.html#optimization) · [验收步骤](acceptance.md#本地视频优化)

未安装 Video2X 时，工具页和外部工具设置提供下载、导入 ZIP 和选择已有目录的入口。已有任务保留在引导下方。组件检查通过后恢复原有操作。

「工具」默认显示视频优化队列。添加文件夹进入选择子页，保留顶栏和常规窗口的工具栏。试优化先选片段，再在同一窗口内播放两幅同步画面。HTML 用模拟数据，桌面回归用本地测试片段和替代处理器。

## 课程订阅

在资源库第二行进入[我的订阅](screens/subscriptions.png)或[添加订阅](screens/subscription-add.png)。[预览](screens/subscription-preview.png)展示实际地址、发布者、条目和更新选项。[设置](screens/subscription-settings.png)提供分享、换址和退订。[浅色紧凑窗口](screens/subscriptions-compact.png)保留检查和打开入口。实际应用由清单桌面回归生成，验收见 U01–U05。

## 推荐课程库

[体验多份清单](preview.html#recommended) · [首次使用](preview.html?first=1#recommended) · [效果图](gallery.html#recommended) · [发布与更新设计](../docs/subscriptions/recommended.md)

从「资源库」进入，搜索、下载或更新课程清单。[桌面更新](screens/courses-list.png) · [紧凑窗口](screens/courses-compact.png) · [版本历史](screens/courses-history.png) 由清单回归使用独立的模拟书单生成。HTML 原型使用离线样例，刷新页面恢复初始状态。操作验证见 R01–R05。

## 本地清单

阅读页的[双语说明](screens/manifest-description.png)和[浅色效果](screens/manifest-description-light.png)由清单测试生成。标题可换行，说明默认预览三行。点击「展开全文」阅读原段落，点击章节标题单独切换目录。对应验收 L08。

「资源库」支持打开与新建清单。[交互路径](preview.html#library)演示折叠阅读、列表下载与编辑。[桌面效果图](gallery.html#local-reader)由[清单专项测试](../tests/Manifests.cs)加载[流体力学示例](../docs/subscriptions/fluids.json)生成。阅读时点击标题展开。[课程链接](gallery.html#local-links)与子条目列表可分别进入选择页。编辑时常规窗口并排显示大纲和表单，紧凑窗口按页切换。目录默认收起，支持[按名称定位](screens/manifest-search.png)。[本地章节](screens/manifest-publication.png)可登记 B 站发布状态，[推荐清单](screens/manifest-recommended.png)只读。验收见 L01–L12。

![深色队列与五种任务状态](screens/queue.png)

## 外部工具

[深浅色基准](gallery.html#external-tools)由桌面回归生成，覆盖目录、更新提示、回滚和清理。沿用单窗口设置弹层和现有按钮。检查到更新时在设置图标显示强调色圆点，进入设置可看到「外部工具 · 有可用更新」。验收见 Q10、Q11。

## 阶段 C 暂存管理

从设置打开「管理暂存文件」，核对无待清理文件和有残留文件两种状态。深色 1280 × 850 和浅色 900 × 640 由桌面回归导出，按 Q06、Q07 复现。[暂存管理图册](gallery.html#temporary) · [验收步骤](acceptance.md)

## 首版桌面实测

[深色 1280 × 850](screens/desktop-media.png) · [浅色 900 × 640](screens/desktop-compact.png) · [试用更多媒体选项](preview.html?media=1#bili)

两张图采用固定响应驱动 Avalonia 控件，便于对照右侧的媒体选项、半选和窄窗口布局。原型默认保留最初 29 张设计稿的状态。首版桌面资源库使用本地链接，站点账号由实际接入的平台提供，暂时只有哔哩哔哩扫码登录。

## 分组与单文件设置

[深色 1280 × 850](screens/outputs-dark.png) · [浅色 900 × 640](screens/outputs-compact.png)

2026-12-16 选择页新增“设置范围”和“恢复统一设置”。相同能力的文件可以分别调整。S08、S09 的混合样本通过桌面回归，后缀变化的再次确认另由协议回归覆盖。两场会议共四个文件。数据表统一选 JSON，第二场单独改成 CSV。录音选择 FLAC，讲义固定为 PDF。使用 [Desktop.cs](../tests/Desktop.cs) 的 mixed 样本复核。可将环境变量 SHILIU_SCREENS 设为已存在的临时目录，运行桌面回归输出两张 PNG，审阅后再更新基准。

### 有声书与按模式声明的章节

[深色 1280 × 850](screens/book-dark.png) · [浅色 900 × 640](screens/book-compact.png)

桌面回归的 book 样本复用已有媒体选项。仅音频时允许写入章节，切换到仅视频后隐藏开关并清除章节意图，画质档位使用来源提供的名称。见 [S16](acceptance.md)。

### 历史规格变化和独立音频容器

[深浅色效果图](gallery.html#spec-review)由桌面回归生成。再次下载时若来源取消章节能力，展示原规格和当前规格。取消保留原意图，接受后返回选择页重新核对。广播样本可单独设置 AAC 编码和 M4A 或 MKA 容器。

### 批量核对和跨站预览

[普通文件逐项核对 · 浅色 900 × 640](screens/batch-compact.png) · [预览登录确认 · 深色 1280 × 850](screens/preview-login-dark.png)

`mixed` 样本可在选择 JSON 后核对两张数据表，再单独覆盖第二张。`cross` 样本在预览讲义时要求向合作站点授权。两张基准均由桌面回归通过 `SHILIU_SCREENS` 输出。

## 阶段 A 选择器基准

界面保留原有顶部导航、两栏选择器和底部提交栏。批量地址有失败项时，通过「解析结果」查看原因和单条重试入口。媒体选项提供「逐项核对」、支持数量和待确认数量。附件预览与保存清单在原窗口内打开。用 [Desktop.cs](../tests/Desktop.cs) 的 B 站固定响应复现两种窗口尺寸。见 [阶段 A 基准截图](gallery.html#phase-a)。

## 阶段 B 选择器基准

课程、音频、互动视频和回放复用选择页。课时深链显示命中的课时，音频显示原音轨及歌词开关。互动视频展开单个分支后显示路径的片段与后续选项，保存清单仍在原窗口确认。运行桌面回归可在 `SHILIU_SCREENS` 指定的目录输出 `phase-b-compact.png`。详见 [阶段 B 桌面验收](acceptance.md#b-站阶段-b)。

## 后续实现沿用什么

| 设计问题 | 查看位置 | 用法 |
| --- | --- | --- |
| 页面长什么样 | [效果图册](gallery.html) 和 [原图](screens/) | 查布局、列对齐、对话框、各状态的视觉权重。图册注明复现操作和尺寸 |
| 鼠标点下去会发生什么 | [单文件原型](preview.html) | 切换主题、筛选、展开分 P、取消附件、模拟登录和失败 |
| 应该取什么值 | [设计语言](visual.md) 和 [tokens.json](tokens.json) | 数值统一从语义键查找，图片不用于取色 |
| 哪些部分跨页面复用 | [公共组件](components.md) 和 [图标路径](assets/icons.json) | 查布局尺寸、组件责任、交互反馈、键盘及 Avalonia 实现建议 |
| 哪些场景需要特别处理 | [下载与资源库](flows.md) 和 [站点登录](accounts.md) | 查选择范围、异常、跨来源、附件补下及原任务恢复 |
| 如何判定完成 | [验收清单](acceptance.md) | 用相同样例、主题和窗口尺寸验证 |

### 三个不随站点改变的决定

1. **单窗口，固定导航。** 顶层为「下载队列」「历史记录」「资源库」「工具」。选择下载内容是从当前页面进入的子页，「全部站点与账号」放在设置里。不使用 Dock、可停靠工具窗或拖动分割条。
2. **入口保留上下文。** URL 和资源库通过[通用资源树](../docs/resource-tree.md)提供入口位置和初始选择。两者进入同一选择页，返回时保留原来的选择、搜索和位置。资源树深度不限，磁盘目录独立设置。
3. **用户只决定结果。** 可以显示来源、是否需要登录、文件类型、画质和路径。站点解析、传输协议、策略标识与引擎由程序处理。新增平台时先判断能否复用已有能力。

![链接指向 P2 时的选择范围和保存预览](screens/bili.png)

## 原型和正式版的界线

- **可在当前稿验证**　点击「示例」选择结果形态，切换下载范围，勾选文件，查看完整路径，筛选任务，暂停或继续样例，按年份查会议，体验站点账号、超时及重新登录。操作只影响页面内存，刷新复位。
- **原型的实现限制**　原型按示例名称生成部分范围按钮、序号、统计和登录方式。正式版由适配器提供这些数据，公共组件不复制示例中的站点判断和固定层级。
- **视觉占位**　速度、时间、进度、身份、磁盘容量、路径和标题栏按钮均为演示内容。不同画面复用样例，账号与其他页面的任务没有真实依赖。搜索历史、目录选择、批量控制、订阅、补下、队列提交等只展示入口、示例或预览。
- **正式版目标**　识别地址、追加任务、保存偏好、鉴权、执行与恢复真实下载、打开文件、持久化历史。下面各文档中超出上述演示能力的行为均为开发要求或实现建议。

## 维护方式

本目录为界面基准。原型说明交互，截图说明视觉，数值来自 [tokens.json](tokens.json)，边界行为以对应流程文档为准。原型中为演示而出现的「示例」「模拟登录成功」等不进入正式产品。若实现中需要调整，记录原因并同步受影响的原图、图册说明、数值和用例，保留未改动页的基准。

图册和原型可直接离线打开。移动图册时一并保留同级 `screens/`。开发时的临时截图存到 `output/playwright/`，避免覆盖基准图。
