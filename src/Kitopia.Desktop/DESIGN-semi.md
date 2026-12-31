---
version: 4.0.0
name: Kitopia Fluent 2 × Semi
description: 以情景编辑节点为视觉基准的 Kitopia 桌面设计规范。Fluent 2 负责空间和反馈，Semi 负责控件和信息密度。

# 设计速查：颜色为画刷原色，透明度见正文；尺寸为 Avalonia 逻辑单位（DIP）。
colors:
  primary: "#0064FA"
  primary-hover: "#0052D9"
  primary-active: "#0041B2"
  primary-light: "#E8F3FF"
  canvas: "#F5F6F8"
  bg-card: "#FFFFFF"
  success: "#107C41"
  warning: "#B74700"
  danger: "#C42B1C"
  dark-primary: "#4CC2FF"
  dark-primary-hover: "#3AA8E0"
  dark-primary-active: "#288DC2"
  dark-canvas: "#181818"
  dark-bg-card: "#242424"
  dark-success: "#6CE89F"
  dark-warning: "#FFBD7A"
  dark-danger: "#FF9990"
typography:
  page-title: { fontSize: 22 }
  body: { fontSize: 14 }
  control: { fontSize: 13 }
  caption: { fontSize: 12 }
  node-title: { fontSize: 13, fontWeight: 600 }
  port: { fontSize: 12.5 }
rounded: { sm: 4, md: 6, lg: 12 }
spacing: { extra-tight: 4, tight: 8, base-tight: 12, base: 16, base-loose: 20, loose: 24, extra-loose: 32 }
heights: { control-sm: 24, control-default: 32, control-lg: 40 }
components:
  button-standard: KitopiaStandardButton
  button-danger-outline: KitopiaDangerOutlineButton
  button-danger-subtle: KitopiaDangerSubtleButton
  card-fluent: KitopiaCard
  plugin-card: KitopiaPluginCard
  plugin-progress: KitopiaPluginDownloadProgress
---

# Kitopia 桌面设计规范 · Fluent 2 × Semi

**先看清对象，再找到操作，最后按需展开细节。** 情景编辑器里，用户能沿着端口阅读流程，在节点内改值，出错时直接在原处看到原因。搜索、设置、插件和下载也应有同样的阅读顺序，无需长得像一张流程图。

本文面向 `Kitopia.Desktop`。标为“现有”的规则记录实现，其余是新增或改版界面的设计目标，不要求批量重绘旧界面。页首 YAML 用于设计速查，不是运行时资源字典。尺寸均为 DIP，不是物理像素；`12,8` 表示水平 12、垂直 8。

## 1. 三个设计决定

| 遇到的问题 | 采用的规则 | 在 Kitopia 中的表现 |
| --- | --- | --- |
| 哪些内容应该浮起来？ | **Fluent 2：按空间关系分层。** 同一平面靠对齐和留白分组，遮挡其他内容的对象要有清晰边缘。 | 设置共用一块底面；画布节点、菜单和对话框有独立表面。 |
| 同屏需要放多少内容？ | **Semi：按任务选择密度。** 重复项共享列和操作位置，控件尺寸服从阅读节奏。 | 文件列表紧凑，设置行允许说明换行，主操作位置稳定。 |
| 什么时候显示更多信息？ | **Kitopia：按对象状态展开。** 名称和常用操作常驻；进度、诊断、预览就地出现。 | 节点有条件页脚，下载任务出错才展开原因和重试。 |

设计新页面时先尝试一列对齐的内容。需要横向比较就用表格；对象能独立移动、遮挡或作为整体操作时再用卡片；只在需要临时选择或确认时打开浮层。**同一层不要同时靠底色、重描边和投影重复分组。**

## 2. 视觉基准：情景方法节点

以下取自现有 [节点样式](Windows/TaskEditors/TaskEditorStyles.axaml)、[方法节点模板](Windows/TaskEditors/NodeTemplates.axaml) 和 [输入模板](Windows/TaskEditors/NodeInputTemplates.axaml)。保留这些比例和交互，不把通用表单或页面标题的尺寸覆盖到画布上。

```text
编辑态示意 · 一个方法节点
╭─────────────────────────────────────────╮
│ 断点   ●  节点名称                耗时图标 │  识别对象与状态
├─────────────────────────────────────────┤
│ ○ 输入名   [就地编辑]            输出名 ○ │  从左到右读数据
│ ○ 参数名   [当前值]                      │
├─────────────────────────────────────────┤
│ 进度 / 错误说明 / 高级选项 / 固定预览     │  各自满足条件才显示
╰─────────────────────────────────────────╯
```

| 部位 | 现有规格 | 可迁移的原则 |
| --- | --- | --- |
| 外壳 | `Node.Editor` 最小宽 180；`KitopiaPopoverCardBrush` 实底，外圆角 12，常态描边 1，`KitopiaCardBoxShadow` | 可重叠的内容必须能遮住下层线条。不要给所有页面模块套节点外框。 |
| 标题 | `KitopiaPrimaryLightBrush` 浅强调底，上方内圆角 11，内距 `12,8`；状态点直径 7，标题 13 / SemiBold，列间距 8 | 颜色集中在小范围。先读名称，耗时等次要信息可通过图标查看。 |
| 主体 | 上下留 6；左输入、中内容、右输出；端口行默认内距 `10,4`，标签 12.5；连接圆环直径 12、线宽 2 | 同类信息沿同一轴对齐，常改的值就地编辑，不为每个参数再开弹窗。 |
| 页脚 | `KitopiaPopoverCanvasBrush`，顶部分隔 1，内距 `12,6`，内容间距 4；运行进度条高 3 | 没有附加信息就不留空栏。失败时保留对象、输入和完整错误的查看入口。 |
| 节点库 | `Node.View` 最小宽 0，横向拉伸，标题内距 `10,6`，隐藏断点和页脚 | 浏览态保留识别特征，去掉只属于执行和编辑的操作。 |

### 别把三种颜色读成一种状态

- **端口色表示数据类型。** 输入按 `InputObject.SerializeType`，输出按 `EffectiveType`，共用 [NodeTypeNameConverter.PortBrush](Converter/TaskEditor/NodeTypeNameConverter.cs)。例如布尔端口的红色不是报错。保留端口名称、类型提示和连线方向，不把类型色用作整张卡片的底色。
- **状态点和边框表示验证或运行状态。** 对照 [NodeStatus](../Kitopia.Desktop.Features/CustomScenario/ScenarioMethodNode.cs)：未验证用中性，已验证用成功色，错误用危险色，初步验证用警告色，运行中用强调色。未验证描边 1，其余状态描边 1.5。已验证不等于执行成功。
- **强调轮廓表示操作对象。** 选中用 2 的强调描边和悬停阴影；当前调试节点另有 3 的警告色内框，不拦截点击。悬停或选中会改变外框，不能只靠外框传达错误。保留状态点、错误文本、运行进度和调试信息。

### 编辑器专属边界

[TaskEditor](Windows/TaskEditors/TaskEditor.axaml) 通过 [NodeTemplatesSelector](Windows/TaskEditors/NodeTemplatesSelector.cs) 区分编辑和浏览模板。调整工具栏、节点库、属性区时，遵循以下约束：

- 普通高级端口已连接时仍要可见；触发上下文输出遵循自己的可见性规则。不能为了紧凑隐藏已有连线的端点。
- 保留断点、缩放手柄、拖动区和连接锚点。端口悬停只放大圆环至 1.15 倍，不移动节点或挤开邻行。不要给整个节点加悬浮位移动画。
- 画布保持连续，工具栏承载运行和调试，侧栏承载查找与配置。不要在节点库外再套一组同等强调的卡片，也不要把节点的断点、彩色端口和状态点复制到普通列表。

## 3. 表面、材质与主题色

### 先选表面，再选颜色

| 场景 | 复用资源 | 使用方式 |
| --- | --- | --- |
| 窗口和页面 | `KitopiaWindowBackground` / `KitopiaWindowOpaqueBackground` | 使用窗口材质的页面底板透明；材质不可用时由窗口回退到实底。导航与内容用留白、选中背景区分。 |
| 同层列表、表单 | Semi 文本与填充、`ListBoxItemSelectedBackground` | 默认共用父级底面。只有悬停、选中、编辑中的局部需要填充，不逐行投影。 |
| 普通独立卡片 | `KitopiaCardBackgroundBrush` / `KitopiaCardHoverBackgroundBrush` | 常态背景画刷 35%，悬停 45%。只调画刷，不给容器设置整体透明度。 |
| 画布节点、需要遮挡的浮层 | `KitopiaPopoverCardBrush` / `KitopiaPopoverCanvasBrush` | 前者为内容实底，后者为次级实底。节点、菜单文字下面不能透出连线或其他文字。 |
| 临时浮层和模态任务 | `KitopiaModalBoxShadow` | 用于需要脱离当前平面的内容；已有系统窗口阴影时不再叠一层。 |

窗口透明度与卡片画刷透明度是两件事。窗口策略见 [App.axaml.cs](App.axaml.cs) 和 [窗口样式](Styles/Styles.axaml)，不要在页面上写死模糊效果或再乘一次不透明度。Web 示意图可用实色模拟层级，不把 CSS 阴影、单位或色值直接粘进 AXAML。

### 明暗主题速查

以下为 [浅色](Styles/Light.axaml)、[深色](Styles/Dark.axaml) 和 [共享警告主题](../Kitopia.Feature.Avalonia/Views/DeviceCommunication/DeviceCommunicationStyles.axaml) 中的现有值。八位颜色采用 Avalonia 的 `#AARRGGBB`。百分比表示画刷不透明度，非最终屏幕颜色。

| 语义 / 资源 | 浅色 | 深色 |
| --- | --- | --- |
| 主强调 `KitopiaPrimaryBrush` | `#0064FA` | `#4CC2FF` |
| 悬停 / 按下 `KitopiaPrimaryHoverBrush` / `KitopiaPrimaryActiveBrush` | `#0052D9` / `#0041B2` | `#3AA8E0` / `#288DC2` |
| 弱强调 `KitopiaPrimaryLightBrush` | `#E8F3FF` | `#4CC2FF` × 15% |
| 实底 `KitopiaPopoverCanvasBrush` / `KitopiaPopoverCardBrush` | `#F5F6F8` / `#FFFFFF` | `#181818` / `#242424` |
| 卡片常态 / 悬停原色 | `#FFFFFF` / `#F9FAFB` | `#242424` / `#2E2E2E` |
| 卡片 / 控件描边 `KitopiaCardBorderBrush` / `KitopiaControlBorderBrush` | `#0F000000` / `#D1D5DB` | `#1FFFFFFF` / `#29FFFFFF` |
| 控件悬停 / 按下 `KitopiaControlHoverBackgroundBrush` / `KitopiaControlPressedBackgroundBrush` | `#F3F4F6` / `#E5E7EB` | `#2A2A2A` / `#323232` |
| 成功 `KitopiaBadgeSuccessForeground` | `#107C41` | `#6CE89F` |
| 警告 `KitopiaBadgeWarningForeground` | `#B74700` | `#FFBD7A` |
| 危险 `KitopiaBadgeDangerForeground` | `#C42B1C` | `#FF9990` |

正文优先 `SemiColorText0`，一般说明用 `SemiColorText1`，次要元数据用 `SemiColorText2`。不要把关键路径、失败原因或唯一操作提示降到禁用色。品牌色表示主要操作和当前选择，不按模块再发明一套蓝色。

**颜色不是任意可配对的。** 例如按不透明 sRGB 计算，白字在浅色主题主蓝上约为 5.00:1，在深色主题主蓝上仅约 2.01:1；浅色主蓝文字在 `#E8F3FF` 上约为 4.45:1，也未达到普通文字 4.5:1 的目标。优先复用主题的前景与背景组合；弱强调底可配正文色，另用图标或指示条表达选中。透明材质需看实际合成结果。

## 4. 排版、间距与几何

### 字体和图标

沿用应用字体与系统语言回退。下表是桌面默认层级，节点使用第 2 节的专属比例。

| 内容 | 字号与层级 | 参考入口 |
| --- | --- | --- |
| 页面标题 | 22，一页一个视觉主标题 | `KitopiaPageTitleText` |
| 分组标题 | 由 Semi 标题级别决定，不与页标题争重 | `SectionHeaderText` |
| 正文 / 控件 | 阅读用 14，操作标签和紧凑标题用 13 | `KitopiaStandardButton` 的文字为 13 |
| 副标题 / 元数据 | 13 / 12，次级色；仅在补充上下文时使用眉题 | `KitopiaPageSubtitleText` / `KitopiaPageKickerText` |

- 操作图标默认 16，主要工具可用 20。优先现有 [图标资源](Styles/Icons.axaml) 和 `FluentFont`，同组保持相同线重。选中时可加强填充，但不能改变占位宽度。
- 时间、进度、大小按列对齐；有条件时使用等宽数字。长路径优先保留文件名，截断处提供完整查看或复制入口。不要用缩小字号解决翻译溢出。
- 只有图标的按钮必须有可访问名称和提示。图标是内容，按钮才是命中区；不能让用户必须点中一条细线。

### 密度与圆角

| 维度 | 默认值 | 例外与边界 |
| --- | --- | --- |
| 间距 | 4 关联信息，8 相邻控件，12 紧凑分组，16 标准内距 | 区块之间 20 或 24，独立区域可用 32；密集端口保留现有局部间距。 |
| 控件高度 | 紧凑 24，标准 32，突出操作 40 | 作为设计起点，优先最小高度；现有编辑器工具栏可保留 34，数据行无需跟随按钮高度。 |
| 圆角 | 小标记 4，按钮、输入、列表选中区 6，独立卡片 12 | 新浮层按内容取 6–12。相邻拼接边不重复倒圆；只有头像、连接点等有明确形状语义的元素用圆形。 |
| 描边与投影 | 一般边缘 1，静态同层内容无投影 | 独立对象复用 `KitopiaCardBoxShadow`，悬停用 `KitopiaCardHoverBoxShadow`；焦点、选中和调试轮廓不受装饰边框限制。 |

## 5. 控件与组合模式

### 操作与字段

| 意图 | 优先复用 | 设计要求 |
| --- | --- | --- |
| 提交、安装、确认 | Semi `SolidButton` + `Classes="Primary"` | 同一决策区最多一个实色主操作。没有主流程的工具栏可以全部使用普通按钮。 |
| 浏览、取消、次操作 | `KitopiaStandardButton` | 标准最小高度 32、水平内距 12、圆角 6。同行按钮基线和高度对齐。 |
| 行内操作、跳转 | `BorderlessButton` / `KitopiaLinkButton` | 用动词或明确的目标名。高频操作常驻，更多操作可收进菜单。 |
| 移除、撤回、删除 | `KitopiaDangerSubtleButton` / `KitopiaDangerOutlineButton` | 行内弱化，确认时写明对象与后果；危险动作不冒充普通主操作。 |
| 输入、选择 | Semi `TextBox`、`ComboBox`、`CheckBox`、`ToggleSwitch` | 标签独立于占位符。开关表达立即生效的二元设置；需要提交的多选用复选框。校验失败保留输入并在字段旁说明修正方法。 |
| 标签与状态 | `KitopiaBadgeTagButton`、对应语义的徽章画刷 | 可点的筛选项才用按钮。只读状态用文字或徽章，平台、版本、时间不必都装进胶囊。 |

### 从节点迁移到普通页面

**示例：下载列表。** 继承节点的阅读顺序，去掉标题色带、端口、阴影和独立外框。所有行共用名称列、状态列和操作列。下图是同一个任务的三种状态，不是三个并排模块。

```text
进行中    资源包名称              42% · 18 MB/s      暂停    更多
          ━━━━━━━━━━━━━━━━━───────
失败      资源包名称              下载失败            重试    更多
          磁盘空间不足。请释放空间或更换保存位置。
完成      资源包名称              已完成              打开    更多
```

标题行不因进度变化左右跳动；错误出现时向下扩展。完成时收起进度，不为已结束任务保留空白页脚。只有真正可用的操作才显示为可执行。

| 页面 | 优先呈现 | 空间不足时 |
| --- | --- | --- |
| 搜索与文件结果 | 输入区与结果共用一个浮层。选中行同时给出背景和定位标记。文件多列模式参考 [Everything 文件列表](Controls/EverythingFileListControl.axaml)：表头与行高 28、字号 12、行圆角 6。 | 先隐藏低优先级元数据，保留名称、类型和当前选择；不要把每条结果改成一张卡片。 |
| 设置 | 分组标题下，左侧名称与说明，右侧控件；相关高级项就地展开。 | 控件移到说明下方，保持标签关联和键盘顺序，不让路径挤掉选择按钮。 |
| 插件市场 | 网格对象复用 `KitopiaPluginCard`；首行放图标、名称和状态，作者、平台次之。 | 统计移到第二行，管理动作收进菜单；安装进度复用高 4 的 `KitopiaPluginDownloadProgress`，不套第二张卡片。 |
| 插件详情 | 市场与已安装插件共用 `PluginDetail`，弹窗居中，常规尺寸 800 × 600 DIP。版本记录按版本号、时间、变更与操作排列，当前版本只标记一次。 | 宿主空间不足时，四周各留 20 DIP，宽高分别收缩。介绍和版本记录在正文内滚动，加载内容不改变弹窗大小；标题、关闭按钮和下载进度留在滚动区外。 |
| 设备与通信 | 设备身份、连接状态、消息送达状态分开表达。兼容性提示复用共享警告浮层。 | 先折叠技术详情，保留失败原因和可行操作；发现设备不等于消息已送达。 |
| 截图工具栏 | 按绘制、编辑、完成分组，以选中底色和图标标明当前工具。 | 次要操作进入更多菜单；不遮挡当前操作点，不以大面积模糊干扰选区。 |
| 菜单与对话框 | 菜单贴近触发点，图标、名称、快捷键分列；对话框只处理一个决策，标题说清操作对象。 | 优先让正文滚动，保留取消与确认；关闭后焦点回到触发处或合理的后继项。 |

## 6. 反馈与动效

**选中、键盘焦点、悬停、执行状态相互独立。** 悬停只预告可操作范围；按下加深局部填充；选中在指针移走后仍可识别；焦点需要独立可见的轮廓。禁用项不响应按压，必要时在旁边解释前置条件。加载中保留任务名称和可用的取消入口；空结果说明下一步，不展示空卡片骨架。

复用 [共享动效](Styles/Styles.axaml)，同一元素一次只选一种入场方式。按类名启用的入场动画通过 [EntryMotion](Controls/EntryMotion.cs) 的附加属性交给匹配控件，卸载或取消匹配时中止。不要给常用控件类型挂带条件的 `Style.Animations`，否则未匹配的控件也会创建关键帧订阅。`kitopia-enter-*` 仅匹配使用该动效的控件类型：`up` 用于 StackPanel、Border，`scale` 用于 Border，`fade` 用于 Grid、StackPanel、TextBlock（含 SelectableTextBlock）、TreeView、DataGrid，`slide-left` 用于 StackPanel。扩展到新类型时，在对应选择器中显式加入该类型；不要用 `:is(Control)` 全局监听类名和可见性，否则普通列表行也会为未使用的动效分配对象。

| 对象 | 时长 | 方式 |
| --- | --- | --- |
| 按钮、导航与页签背景 | 80 ms | `Motion.Feedback`，局部填色；设置分类选中即时切换。 |
| 边框、前景、`kitopia-enter-fade`、弹出菜单 | 110 ms | `Motion.State`，菜单从上方 3 淡入；不插值阴影。 |
| 主窗口切页、引导步骤、移动端紧凑聊天 | 155 ms | `Motion.Enter`，分别从下方 4、左右 5、左右 4 淡入，只动画新内容。 |
| `kitopia-enter-scale` / `kitopia-enter-up` / `kitopia-enter-slide-left` | 155 ms | 缩放 0.985 到 1，或从下方、右侧 5 移入；用于独立浮层或整块内容。 |
| 桌面通知退出 | 100 ms | `Motion.Exit`，立即停止接收点击，淡出后移除；无需展示时直接移除。 |

[Motion](../Kitopia.Feature.Avalonia/Motion.cs) 只提供时长与开关。Windows、Android、iOS 在加载样式前读取系统偏好，关闭动效时时长为零；系统设置变更后重启应用生效。这里不控制第三方控件内部动画。高频搜索、滚动复用、端口拖线和进度更新不重复触发入场。使用 `CubicEaseOut`，不改变布局尺寸，不依靠动画结束才交付焦点或结果。

主窗口先更新选中项，再在 UI 调度队列中只解析最后一个待处理路由。选中不等于已显示：聊天页加载后才按前台会话处理消息。隐藏再显示保留设置搜索；期间切换路由后又回到原字段时，重新定位该字段。视图构造仍须在 UI 线程完成，不要在构造器里同步等待 I/O。主窗口与引导页各自持有一个 [PageEntrance](Controls/PageEntrance.cs)，切换方向时中断旧动画，隐藏主窗口或卸载对应视图时取消；不静态缓存目标、保留离场页面或设置常驻轮询。

## 7. Avalonia 落地顺序

1. **先找现有入口。** [App.axaml](App.axaml) 加载 Semi、Ursa 的 Semi 主题、明暗资源和 [Kitopia 控件主题](Styles/FluentUiStyles.axaml)。Fluent 2 是空间和反馈的设计依据，不是再挂一套全局控件主题的理由。
2. **按作用域复用。** 页面外边距复用 `KitopiaPageMargin`；同层分组用无投影的 `KitopiaSection`，需要身份区或独立操作区时组合 `KitopiaCardHeader` 和 `KitopiaCardFooter`。可交互的独立卡片用 `KitopiaCard` 或 `KitopiaPluginCard`；`KitopiaCardBorderless` 仍带阴影，不等同于平面分组。编辑器的 `.field`、节点和连接器样式留在编辑器内，不扩大为全局选择器。
   - 等宽卡片集合在 `ItemsControl` 上设置 `VerticalAlignment="Top"`，面板使用 `UniformGrid.kitopia-cards`。由 [GridColumns](Converter/GridColumns.cs) 按网格自身宽度 700 / 1060 / 1420 切到 2 / 3 / 4 列，间距 12。避免在全局样式用 `ContainerQuery` 监听整棵子树。长列表、表格、长度差异大的内容不要套用等高网格。
   - 首页按操作分类、全部设置按设置分类使用 `VirtualizingStackPanel`。设置保留逻辑行供搜索和条件显示使用，只有视口附近的分类需要布局。定位时先让分类进入视口，再定位字段。伴侣程序检测与菜单文件读取在后台执行，卸载或重新加载后丢弃旧结果。
   - 设备通信页在共享项目中，移动端保留独立的边距默认值；不要依赖桌面宿主独有的控件或画刷。
3. **主题变化交给资源。** 用 `DynamicResource` 引用主题画刷和控件主题，不在页面复制色板。新增语义色须先查现有资源，确有缺口时在所属层同时定义明暗两套。共享警告用 `KitopiaWarningIndicatorButton`、`KitopiaWarningFlyoutPresenter`、`KitopiaWarningCard` 和 `KitopiaWarningActionButton`，不要在桌面端重做一份；桌面端紧凑错误浮层复用 `KitopiaErrorFlyoutPresenter`（`Styles/FluentUiStyles.axaml`），保持实底遮挡、`MinWidth`/`MinHeight` 为 0 及内容 `TextBlock` 默认换行。
4. **保留框架行为。** 使用原生控件的焦点、命令、自动化语义与列表虚拟化。模板保留 `x:DataType`，可见文案走语言资源。共享 UI 不依赖桌面宿主，详见 [架构边界](../../docs/development/architecture.md) 与 [代码约定](../../docs/development/conventions.md)。

## 8. 交付前检查

- [ ] **层级**：去掉装饰后仍能看出对象、状态和下一步；没有卡片套卡片、重复眉题、逐行阴影或无意义的彩色标签。
- [ ] **主题**：检查浅色、深色、透明材质与不透明回退。浮层不透字，文字和图标未随容器变淡。普通文字对比度目标至少 4.5:1，必要的非文字状态和焦点指示至少 3:1。
- [ ] **密度**：在最小支持窗口、100% / 125% / 150% / 200% 缩放和中英文长文本下检查截断、换行、列对齐和操作可达性。
- [ ] **输入**：键盘能抵达主要操作，焦点清楚，浮层可以退出；仅悬停显示的信息有键盘或等效入口。状态含文字、图形或其他非颜色线索。
- [ ] **状态**：覆盖默认、悬停、按下、选中、禁用、加载、空结果、失败和恢复。快速操作不会被动效延迟，减少动效后仍能理解变化。
- [ ] **涉及情景时**：对照编辑态与节点库，检查已连接高级端口、触发输出、断点、拖线、选中叠加错误、调试定位和固定预览；不要为一致性牺牲节点的可读性或操作范围。
