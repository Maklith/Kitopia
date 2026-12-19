namespace Kitopia.Desktop.Features.CustomScenario;

// Scenario-only vocabulary: do not change action definitions, persisted method IDs or CLR types.
internal static class ScenarioNodePresentation
{
    internal static readonly Dictionary<string, string> Navigation = new(StringComparer.Ordinal)
    {
        ["kitopia/search"] = "lang.kitopia.nodes.navigate.search",
        ["kitopia/index"] = "lang.kitopia.nodes.navigate.index",
        ["kitopia/window-switcher"] = "lang.kitopia.nodes.navigate.windows",
        ["kitopia/device-chat"] = "lang.kitopia.nodes.navigate.devices",
        ["kitopia/scenario"] = "lang.kitopia.nodes.navigate.scenarios",
        ["kitopia/hotkey"] = "lang.kitopia.nodes.navigate.hotkeys",
        ["kitopia/market"] = "lang.kitopia.nodes.navigate.market",
        ["kitopia/downloads"] = "lang.kitopia.nodes.navigate.downloads",
        ["kitopia/plugin"] = "lang.kitopia.nodes.navigate.plugins",
        ["kitopia/onnx"] = "lang.kitopia.nodes.navigate.models",
        ["kitopia/index-status"] = "lang.kitopia.nodes.navigate.index_status",
        ["kitopia/settings"] = "lang.kitopia.nodes.navigate.settings"
    };

    // Third-party plugins may reuse a KitopiaEx method ID with completely different semantics.
    internal static string Key(ScenarioMethodNode node) => node.ScenarioMethod switch
    {
        { Type: ScenarioMethodType.Action } action => action.ValueName ?? "",
        { Type: ScenarioMethodType.PluginMethod } plugin => plugin.PluginInfo == null ||
            plugin.PluginInfo.PluginBaseInfo.NameSign == "kitopiaex" ? plugin.MethodId ?? "" : "",
        { Type: ScenarioMethodType.Default } when node.Input.Count != 0 =>
            node.Input[0].BindingName ?? node.Input[0].InputObject.SerializeType.Name,
        { } method => method.Type.ToString(),
        _ => ""
    };

    internal static bool IsLegacy(ScenarioMethodNode node) => Key(node) is "OneToTwo" or "interaction.prompt" or
        "保存图片到文件" or "保存图片到指定位置" or "保存图片到指定位置并打开保存目录" or "打开/运行本地项目";

    internal static bool IsSelectionQuery(string? query) => query?.Trim().ToLowerInvariant() is
        "选中文件" or "选中的文件" or "已选文件" or "当前选中文件" or "当前选中的文件" or "获取选中文件" or
        "资源管理器选中文件" or "资源管理器选中的文件" or "获取选中的文件" or "获取当前选中文件" or
        "selected files" or "selected file" or "get selected files" or "explorer selected files" or "$entry.files";

    internal static string? ListKind(ConnectorItem port)
    {
        if (port.InputObject.SerializeType != typeof(IReadOnlyList<string>)) return null;
        if (port.BindingName is "files" or "paths" || port.Title == "lang.kitopia.scenario_input_file_paths") return "paths";
        if (port.Source is not ScenarioMethodNode node) return "text";
        var key = Key(node);
        if (key is "ForEach" or "list.at" or "list.count" or "list.join") return "textOrPaths";
        if (key == "host.search-files") return port.AutoUnboxPropertyName == "Keys" ? "paths" : "text";
        return key is "files" or "interaction.pick-files" or "clipboard.read-files" or "file.list" or "zip.extract" or
            "ffmpeg.compress_images" or "ffmpeg.compress_videos" or "ffmpeg.frames" || key.StartsWith("path.", StringComparison.Ordinal)
            ? "paths" : "text";
    }

    internal static string? Hint(string key) => key switch
    {
        "保存图片到文件" or "保存图片到指定位置" or "保存图片到指定位置并打开保存目录" or "file.overwrite-text" or "StoreValue" => "lang.kitopia.nodes.hint.overwrite",
        "file.delete-permanently" or "DeleteValue" => "lang.kitopia.nodes.hint.delete",
        "system.command" or "process.start" or "OpenRunLocalProject" or "打开/运行本地项目" => "lang.kitopia.nodes.hint.execute",
        "clipboard.write-files" or "clipboard.clear" or "clipboard.restore" or "复制文字到剪贴板" or "复制图片到剪贴板" or "kitopiaex/qr-code" => "lang.kitopia.nodes.hint.clipboard",
        "获取指定区域截图数据" or "kitopia/screenshot" or "kitopia/window-topmost" or "interaction.prompt" or
            "interaction.message" or "interaction.confirm" or "interaction.password" => "lang.kitopia.nodes.hint.interactive",
        "image.save" or "file.recycle" or "file.append-text" or "file.create-text" or "file.copy-new" or "path.copy-many" or
            "path.copy-directory" or "path.move-new" or "path.move-many" or "path.rename-new" or "path.batch-rename" or
            "file.write-csv" or "web.download-new" or "file.create-encoded-text" or "file.create-temp" or
            "path.create-temp-directory" or "path.create-directory" or "zip.create" or "zip.extract" => "lang.kitopia.nodes.hint.files",
        _ when key.StartsWith("interaction.pick-", StringComparison.Ordinal) || key.StartsWith("interaction.input-", StringComparison.Ordinal) ||
            key.StartsWith("interaction.select-", StringComparison.Ordinal) => "lang.kitopia.nodes.hint.interactive",
        _ => null
    };

    internal static readonly Dictionary<string, string[]> Aliases = new(StringComparer.Ordinal)
    {
        ["ForEach"] = ["循环", "遍历", "逐个", "逐项", "loop", "for each"],
        ["Function"] = ["函数定义", "子流程", "局部作用域", "function", "subroutine"],
        ["Call"] = ["递归", "调用子流程", "call", "recursion"],
        ["ParallelCall"] = ["并发", "异步", "等待全部完成", "parallel", "async", "join"],
        ["Expression"] = ["公式", "计算器", "数学函数", "比较", "逻辑", "formula", "expression"],
        ["Record"] = ["结构体", "自定义数据结构", "字段", "schema", "record"],
        ["Map"] = ["映射", "泛型收集", "map"],
        ["ListAppend"] = ["创建泛型列表", "添加元素", "append"],
        ["Condition"] = ["判断", "条件分支", "真假分支", "if"],
        ["Equal"] = ["相等", "等于", "是否相同", "equals", "equal"],
        ["OneToTwo"] = ["OneToTwo", "builtin:OneToTwo"],
        ["OneToMany"] = ["多分支", "两个分支", "一分多", "split", "branches"],
        ["Collect"] = ["收集", "收集结果", "收集循环结果", "map", "filter results", "collect results"],
        ["Try"] = ["失败重试", "失败后重试", "重试", "捕获异常", "异常处理", "错误处理", "try catch", "retry", "retry on failure"],
        ["TriggerContext"] = ["触发上下文", "触发文件", "触发文件路径", "获取触发文件路径", "触发器信息", "触发进程", "触发窗口", "触发时间", "trigger context", "trigger file path"],
        ["String"] = ["字符串", "固定文本", "文本常量", "fixed text", "string constant"],
        ["Boolean"] = ["固定布尔值", "布尔常量", "固定真假", "fixed boolean"],
        ["Int32"] = ["固定整数", "整型", "整数常量", "fixed integer"],
        ["Double"] = ["固定小数", "浮点数", "小数常量", "fixed decimal"],
        ["kitopia/screenshot"] = ["截图", "打开截图工具", "打开截图", "截图工具", "screenshot", "open screenshot tool"],
        ["获取指定区域截图数据"] = ["截图", "选区截图", "截图返回图片", "截图并返回图片", "截图获取图片", "手动截图", "screenshot", "capture image", "screenshot to image", "capture selection"],
        ["获取指定区域截图信息"] = ["截取预设区域", "预设区域截图", "capture preset region"],
        ["capture.screen"] = ["全屏截图", "屏幕截图", "截取屏幕", "capture screen", "full screenshot"],
        ["capture.window"] = ["窗口截图", "截取窗口", "capture window"],
        ["capture.region"] = ["区域截图", "坐标截图", "capture region"],
        ["识别QRCode"] = ["识别二维码", "二维码识别", "识别二维码返回文本", "识别二维码并返回文本", "二维码转文本", "decode qr code", "read qr code", "qr code to text"],
        ["kitopiaex/qr-code"] = ["识别二维码并复制", "识别二维码并复制到剪贴板", "识别二维码复制到剪贴板", "二维码复制", "copy qr code", "decode and copy qr code"],
        ["kitopia/window-topmost"] = ["选择窗口置顶", "手动置顶窗口", "pick window to pin"],
        ["window.topmost"] = ["窗口置顶", "置顶窗口", "设置窗口置顶", "always on top", "pin window"],
        ["kitopia/device-chat"] = ["设备聊天", "切换至设备聊天", "device chat"],
        ["kitopia/search"] = ["打开搜索", "快速搜索", "切换至搜索", "open search"],
        ["host.search-apps"] = ["搜索应用", "查找应用", "搜索程序", "查找程序", "search apps", "search applications", "find app"],
        ["host.search-files"] = ["搜索文件", "查找文件", "search files", "find files"],
        ["host.search-results"] = ["搜索结果", "获取搜索结果", "search results"],
        ["host.selected-text"] = ["选中文本", "选中文字", "获取选中文本", "selected text"],
        ["process.start"] = ["启动应用", "启动程序", "运行程序", "启动进程", "launch app", "start application", "start process"],
        ["OpenRunLocalProject"] = ["打开应用", "打开本地项目", "运行本地项目", "打开文件", "open app", "open local item"],
        ["file.copy-new"] = ["复制文件", "复制单个文件", "复制到新文件", "copy file", "copy a file"],
        ["path.copy-many"] = ["复制文件", "复制选中文件", "批量复制文件", "复制多个文件", "复制文件到目录", "copy files", "copy selected files"],
        ["path.copy-directory"] = ["复制文件夹", "复制目录", "copy folder", "copy directory"],
        ["clipboard.write-files"] = ["复制到剪贴板", "复制文件到剪贴板", "复制文件至剪贴板", "复制选中文件到剪贴板", "copy files to clipboard", "copy file to clipboard"],
        ["复制文字到剪贴板"] = ["复制文本到剪贴板", "复制文字", "copy text to clipboard"],
        ["wait.file-written"] = ["等待写完", "等待文件写完", "等待写入完成", "等待文件写入完成", "等待文件稳定", "wait for file written", "wait for file write completion", "wait for stable file"],
        ["wait.path"] = ["等待出现", "等待文件出现", "等待路径出现", "等待文件存在", "wait for file", "wait for file to appear", "wait for path"],
        ["image.save"] = ["保存图片", "保存截图", "另存图片", "save image", "save screenshot"],
        ["interaction.input-text"] = ["输入文本", "请求输入文本", "输入框", "文本输入", "input text", "prompt for text"],
        ["list.count"] = ["数量", "长度", "计数", "列表长度", "count", "length"],
        ["math.compare"] = ["大于", "小于", "比较", "数值比较", "greater than", "less than"],
        ["path.combine"] = ["拼接", "路径拼接", "拼接路径", "子目录", "subfolder", "join path"],
        ["path.directory"] = ["parent directory", "父目录", "所在目录", "get directory"],
        ["path.move-new"] = ["move a file", "移动单个文件"],
        ["text.concat"] = ["拼接", "文本拼接", "字符串拼接", "拼接文本"],
        ["path.filter-images"] = ["图片", "筛选图片", "过滤图片", "图片筛选"],
        ["ffmpeg.compress_images"] = ["压缩", "图片压缩", "压缩图片", "批量压缩", "无损压缩", "compress images"],
        ["path.move-many"] = ["移动", "归档", "移动文件", "批量移动", "归档原图", "move", "move files", "archive"],
        ["filePath"] = ["固定文件", "固定文件路径", "fixed file path"],
        ["files"] = ["固定文件列表", "fixed file list"],
        ["directory"] = ["固定目录", "固定文件夹", "fixed folder"],
        ["outputPath"] = ["固定保存路径", "fixed save path"],
        ["interaction.pick-file"] = ["选择文件", "选择单个文件", "select file", "pick file"],
        ["interaction.pick-files"] = ["选择多个文件", "选择文件列表", "select files", "pick files"],
        ["interaction.pick-folder"] = ["选择目录", "选择文件夹", "select folder", "pick folder"],
        ["interaction.pick-save-path"] = ["选择保存位置", "选择保存路径", "choose save path"],
        ["interaction.notify"] = ["通知", "提示", "toast"],
        ["text.format"] = ["格式化", "文本格式化"],
        ["math.format"] = ["格式化", "数字格式化"],
        ["mouse.click"] = ["鼠标右键", "右键点击"]
    };
}
