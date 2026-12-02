# KitopiaEx 功能入口

KitopiaEx 的搜索、快捷菜单、情景、截图和 Explorer 功能统一实现 `PluginCore.IAction`。宿主通过插件容器解析动作，并按 `ActionDefinition` 的稳定 ID 和入口面统一展示；动态搜索候选由 `GetSuggestions` 提供绑定值，具体行为在 `ExecuteAsync` 执行。入口实现位于 `Actions/` 与 `ScreenCaptureExs/`；`CustomScenarioMethods/Ocr.cs` 保留情景节点，不再注册重复的 OCR 动作。

| Action ID | 输入 | 功能 |
| --- | --- | --- |
| `kitopiaex/image-compression` | `files`, `image`, `capture` | 图片压缩；支持文件和剪贴板图像 |
| `kitopiaex/video-compression` | `files` | 视频压缩 |
| `kitopiaex/batch-rename` | `files` | 批量重命名文件和目录 |
| `kitopiaex/save-captured-image` | `image`（缺少时可由宿主补充）, `capture` | 保存并打开图片位置 |
| `kitopiaex/image-pin` | `image`（缺少时可由宿主补充）, `capture` | 显示置顶图片窗口 |
| `kitopiaex/screenshot-translate` | `image`（缺少时可由宿主补充）, `capture` | OCR 并翻译截图文字 |
| `kitopiaex/qr-code` | `image`（缺少时可由宿主补充）, `capture` | 识别二维码并复制内容 |
| `kitopiaex/translate-text` | `text` | 打开文字翻译窗口 |
| `kitopiaex/window-switcher` | `sourceWindow` | 按窗口标题筛选并切换 |

`kitopiaex/ocr` 搜索/截图动作由内置 `kitopia/ocr` 取代；插件仍提供 OCR 情景节点。

历史插件方法示例不再作为 KitopiaEx 功能入口。
