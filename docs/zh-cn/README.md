# Kitopia

**启动、速览、截图与自动化，一个快捷键直达。**

Kitopia 是开源（GPL-3.0）桌面效率工具箱。按 `Alt + Space` 启动应用、查找文件、预览 PDF 或描述画面找图；也可框选截图、本地识字、局域网互传，或把重复步骤连成可复用的「情景」。

<div class="kitopia-actions">

[下载 Kitopia](https://github.com/Maklith/Kitopia/releases) [快速开始](#快速开始) [情景编排](#把重复操作连成情景) [AI 与 MCP](#让-ai-起草情景) [English](../en-us/)

</div>

![从「咖啡」逐字补全到「咖啡拉花」，首位结果与右侧预览从单杯咖啡 IMG_4011.png 切换为拉花咖啡 IMG_4024.png](../assets/README/1.8.0/image-search.gif)

*Kitopia 1.8.0 实录（约 4.0 秒）：搜「咖啡」时首项是单杯咖啡 `IMG_4011.png`，继续输入「拉花」后，`IMG_4024.png` 与 `IMG_4023.png` 跃升前两位。需安装 `KitopiaSemanticSearch` 并建立本地图片索引。*

## 快速开始

在 [GitHub Releases](https://github.com/Maklith/Kitopia/releases) 打开对应版本，从 **Assets** 中选择适合设备的安装包。

| 平台 | 下载与说明 |
| --- | --- |
| Windows | 按处理器选择 `win-x64` 或 `win-arm64`，运行 `.exe` 安装器或解压 `.zip` 便携包启动。 |
| Android | 在 Android 6.0+ 安装匹配 APK，使用 Kitopia Mobile 收发局域网消息和文件。 |
| Linux 与 iOS | Linux 尚未覆盖全部 Windows 功能；当前发布流程不提供 iOS 安装包。 |

### Windows 默认快捷键

| 快捷键 | 用途 |
| --- | --- |
| `Alt + Space` | 呼出或隐藏搜索框，启动应用、查找文件或运行情景。 |
| `Space` | 在 Windows 资源管理器中预览选中的文件。 |
| `Ctrl + Alt + Q` | 框选截图并标注，安装 `KitopiaEx` 后支持本地文字识别。 |
| `Ctrl + Alt + Y` | 翻译选中文字（可在设置中开启划选后自动翻译）。 |
| `Ctrl + Alt + T` | 切换当前窗口置顶。 |

## 核心功能

### 搜索应用、文件与文档内容

支持列表与分栏预览切换、拼音匹配应用、置顶常用项以及粘贴路径直达目录。全盘检索依赖 Everything；按文档含义或图片描述查找需启用 `KitopiaSemanticSearch` 插件、配置推理后端并完成本地索引。

用中文描述也能查找英文文档：搜索「项目依赖与分层边界」，首位命中 `architecture.md`。

![中文查询命中英文 architecture.md，右侧预览 Architecture boundaries](../assets/README/1.8.0/document.webp)

安装 WebView2 Runtime 后，PDF 预览支持缩放、旋转、翻页与搜索。搜索完整句子 `不止是工具箱，而是可高度自定义的生产力平台`，`Kitopia功能介绍.pdf` 排在首位，右侧第 1 页可见同一句标题。

![搜索正文命中 Kitopia功能介绍.pdf，右侧显示第 1 页同一句标题](../assets/README/1.8.0/pdf-body.webp)

### 截图、本地 OCR 与录屏

截图支持 HDR、滚动拼接、标注与取色；`KitopiaEx` 提供截图 OCR、二维码识别、贴图与翻译。Windows 录屏需安装 `KitopiaFfmpeg`，可录制单屏区域、窗口或整屏，输出 MP4、WebM 或无声 GIF。

按 `Ctrl + Alt + Q` 框住 PDF 标题，点击「文字识别」后可在原图上选取并复制文字。

![框选第一页标题，工具栏高亮「文字识别」](../assets/README/1.8.0/ocr-select.webp)

![OCR 识别结果覆盖 21 个字符：不止是工具箱，而是可高度自定义的生产力平台](../assets/README/1.8.0/ocr-result.webp)

> 本次便携版实拍前，需将压缩包内的 OCR 模型补放到 `%LOCALAPPDATA%\Kitopia\Ocr` 并重启客户端。

### 批量重命名与文件工具

搭配 `KitopiaEx` 可添加前后缀、替换文本、排序与连续编号，执行前预览新旧名称与冲突状态。开启图片压缩时会生成重命名副本并保留原图；否则按预览结果重命名或移动。

取消「保留原始名称」，填入 `摄影选集`，勾选添加序号（起始 `1`、位数 `3`），核对后再执行。

![批量重命名预览：IMG_4021、IMG_4023、IMG_4025 均为待处理](../assets/README/1.8.0/rename-preview.webp)

![批量重命名完成：摄影选集_001.png 到 003.png，错误数为零](../assets/README/1.8.0/rename-done.webp)

执行后 3 个文件的 SHA-256 均与各自原文件逐字节一致。

### 局域网消息与文件互传（Windows 与 Android）

同一局域网内免登录发现设备，经 TCP/TLS 收发消息与文件。发送请求、等待接收与保存确认分别呈现，不以「设备可见」推断传输成功。

以下为两台 Windows 设备（1.8.0 与 1.8.0-rc.3）互传后的完整聊天窗口实拍，含文本消息、`IMG_4026.png`（已完成）、`IMG_4023.png`（已拒绝）和 `IMG_4031.png`（已保存）；两份完成传输的文件均通过原件 SHA-256 校验（未展示 Android 或蓝牙会话）。

![完整 Windows 局域网设备聊天窗口，显示在线设备详情与往返文件状态](../assets/README/1.8.0/lan-chat.webp)

### 插件、本地模型与系统工具

在插件中心按需安装扩展并选择本地 ONNX 推理后端（CPU、Windows GPU 或 Intel OpenVINO 取决于插件、硬件与驱动）。开头的语义搜图演示使用 CPU 上的 `KitopiaSemanticSearch` 1.0.1，已完成 40/40 文件索引（总条目 148、文档 20、图片 20、文本向量 150、图片向量 20）。

![文件索引状态：总条目 148、文档 20、图片 20、文本向量 150、图片向量 20，模型为 EmbeddingGemma 2 Q4](../assets/README/1.8.0/indexed.webp)

<details>
<summary>更多工具：划词翻译、音视频压缩、文件占用与右键菜单</summary>

- **划词翻译**：选中文本按 `Ctrl + Alt + Y` 发送至你配置的翻译服务。
- **图片与视频批处理**：启用 `KitopiaEx` 与 `KitopiaFfmpeg` 后，可按画质或目标体积将图片压为 JPG/PNG/WebP；视频可缩放分辨率、保留音轨、换封装或 HDR 转 SDR。
- **文件占用与快捷菜单**：查看占用文件的进程并解锁或结束；按 `Ctrl + Alt + T` 窗口置顶；按应用定制鼠标快捷菜单。
- **资源管理器右键菜单**：从 Microsoft Store 安装 Kitopia 伴侣程序，在「设置 → 右键菜单」勾选操作。

</details>

## 把重复操作连成情景

无需 AI，即可手动搭出「截图翻译到剪贴板」情景：每次运行框选区域，提取文字、翻译为简体中文并复制到剪贴板。

先启用 `KitopiaEx`，准备好本地 OCR 模型与翻译服务。**翻译服务可能收到识别文字，运行后译文会覆盖剪贴板。** 请先用不含敏感信息的图片测试。

1. 打开 **自定义情景 → 新建情景** 并命名。从「开始」拖线到空白处，选择「运行时选区截图」。
2. **连接执行顺序**：依次把「完成」连向下一个节点的「执行」：**运行时选区截图 → 识别文字和位置 → 合并文字块 → 翻译文本 → 复制文本到剪贴板**。
3. **连接数据**：图片 → 识别节点，文字块 → 合并节点，合并后的文本 → 翻译节点原文（目标语言选「简体中文」），译文 → 剪贴板文本输入。
4. 保存并运行，框选一段文字后粘贴到笔记中检查结果。

以下两张截图来自同一画布，在「合并文字块」处重叠；上方连线决定执行顺序，下方连线传递数据。红色边框表示尚未执行验证前的接线示意。

![开始 → 运行时选区截图 → 识别文字和位置 → 合并文字块](../assets/README/1.8.0/ocr.webp)

![合并文字块 → 翻译文本 → 复制文本到剪贴板](../assets/README/1.8.0/translation.webp)

跑通后可在「情景信息 → 可用入口」选择快捷键、触发器、快速搜索或截图工具栏等入口；如因入参冲突禁用，按提示取消勾选冲突入口即可。

## 让 AI 起草情景

支持 Model Context Protocol（MCP）的助手可以帮你起草情景，由你审查后再决定是否保存和运行。Kitopia 的 MCP 服务**默认关闭**。

### 配置 MCP

1. 打开桌面端 **设置 → 情景 MCP 服务**，开启本机访问。
2. 在 **Agent 配置** 中选择可信客户端并重启或重载。支持检测 Pi、Codex、Claude Code、OpenCode、Cursor 和 Gemini CLI。自动配置会把地址与**明文令牌**写入客户端用户配置，对所有项目生效。
3. 请助手「列出 Kitopia 中可用的截图和 OCR 节点」以验证连通性（仅写入配置不能确认连接成功）。

![情景 MCP 服务设置页，默认处于停止状态](../assets/README/1.8.0/mcp-settings.webp)

<details>
<summary>手动连接与令牌管理</summary>

选择 Streamable HTTP，使用设置页地址（默认 `http://127.0.0.1:30513/mcp`），仅在可信客户端认证配置中填写 `Authorization: Bearer <token>`，切勿写入提示词或提交到仓库。

共享同一令牌的客户端共享权限。修改端口或重新生成令牌后需重新配置；这两项操作、关闭服务或退出 Kitopia 都会丢弃未保存的 MCP 草稿并取消由该服务发起的任务。

</details>

### 试用提示词

> 帮我创建一个 Kitopia 情景草稿。每次运行时让我框选屏幕区域，提取文字，翻译成简体中文，再把译文复制到剪贴板。先检查缺少哪些节点和参数，不要保存或运行。

请助手打开只读预览，对照上文检查节点、连线、目标语言与剪贴板输出。**静态校验只检查结构，不会实际执行情景。**

### 保存、运行与结果读取权限

**实拍示例（`QA2138 Text Export`）：** 这是用于验证权限的独立追加写入测试情景，不是上面的翻译草稿。它把 `kitopia` 和 `vm-2138` 用 `:` 拼接、转为大写并追加到测试文件。

经 MCP 创建并校验草稿后，分别弹出「保存新情景」与「运行情景」两次授权，均选择「仅允许本次」：

![第一次授权请求：保存新情景](../assets/README/1.8.0/mcp-save.webp)

![第二次授权请求：运行同一情景](../assets/README/1.8.0/mcp-run.webp)

> 说明：在这组 1.8.0 实拍中，授权弹窗显示的是步骤链（其中包含「`定时重复`」，尽管测试脚本只声明了拼接、转大写和追加写入 3 步）及情景 UUID，**未直接显示目标文件路径和待写入内容**。

首次通过 MCP 运行（`21:59:18`）写入 `KITOPIA:VM-2138`；关闭 MCP 后在客户端手动再运行一次（`22:00:30`），输出文件内容为 `KITOPIA:VM-2138KITOPIA:VM-2138`。

![手动运行后，上次执行时间更新到 22:00:30](../assets/README/1.8.0/second-run.webp)

创建草稿不会保存或执行情景。保存新情景、覆盖已有情景、配置触发器、运行和读取结果各自独立授权。让助手设置断点单步调试前请先关闭该情景的编辑器。**调试会真实执行节点**，查看变量或最终结果同样需要读取结果权限。

## 隐私与常见问题

Windows 默认数据目录为 `%LOCALAPPDATA%\Kitopia`。文件索引与向量保存在本机；MCP 监听本机回环地址，但 AI 助手可能把内容发送到外部服务。使用在线翻译、AI 助手或设备互传前请核对发送对象与内容。

<details>
<summary>为什么全盘搜索找不到文件？</summary>

确认 Everything 已安装并运行，试试 `@报告`。想省略 `@`，可在文件索引设置中开启对应选项。

</details>

<details>
<summary>索引与 OCR 会占用多少资源？</summary>

开销取决于文件数量、模型和硬件。可在状态页查看进度，调整 CPU 限制或切换加速后端。

</details>

<details>
<summary>手机和电脑无法互相发现怎么办？</summary>

确认处于同一局域网，排查访客网络、路由器客户端隔离与 Windows 防火墙的专用网络权限。

</details>

<details>
<summary>快捷键与其他应用冲突怎么办？</summary>

在快捷键管理中修改按键或鼠标侧键，也可限定生效进程或排除特定应用。

</details>

## 开源与社区

[GitHub](https://github.com/Maklith/Kitopia) · [反馈问题](https://github.com/Maklith/Kitopia/issues) · [插件 SDK](https://github.com/Maklith/PluginCore) · [GPL-3.0](https://github.com/Maklith/Kitopia/blob/HEAD/LICENSE) · [DeepWiki](https://deepwiki.com/Maklith/Kitopia)

[架构指南](../development/architecture.md) · [构建与测试](../development/verification.md) · [中文演示文稿](https://github.com/Maklith/Kitopia/blob/HEAD/docs/演示文稿1.pptx) · [English slides](https://github.com/Maklith/Kitopia/blob/HEAD/docs/en-us/演示文稿1.pptx)
