# ScreenSlop 需求备忘

## 通用约束
- 所有代码 / XAML / 项目文件一律 `\t` 缩进，禁止 4 空格。
- 命名简洁，禁止 Helper / Provider / Bridge / Model；命名空间与文件夹一致。
- 注释极简，不写俏皮话。
- 界面动画统一 MD3 曲线，改动画前先确认，别擅自改用户已认可的时长。
- 设置页确认框用主窗口内的 `ConfirmAsync` 和 Fluent 主题的 ContentDialog 资源，支持键盘确认和取消。
- “外观”包含语言、主题、动画和预览卡片设置。“常规”只放启动和更新。
- 更新确认框只提示新版和重启。文案不重复用户本来就预期的行为。
- 配置在 `ScreenSlop.exe` 同目录的 `config.json`。首次启动无本地配置时读取旧版 `%AppData%\ScreenSlop\config.json`，旧文件只读。

## Windows 分发
- 只构建 Win64 安装包和便携 ZIP，均使用 .NET 10 Desktop Runtime x64。安装版缺少运行时才从微软下载，便携版要求电脑已安装运行时。
- 本地和 GitHub Actions 统一执行 `packaging/Build.ps1`。发布标签 `vX.Y.Z`，GitHub Releases 正式版用同次构建的安装包、便携 ZIP、`update.json`。
- 启动后定期检查更新，用户确认后下载。安装版和便携版共用更新包，便携升级不创建卸载项或快捷方式。

## HDR 截图（2026-12-25 确认）
- 任一显示器开启 HDR 时，Capture 页显示「HDR 截图模式」，系统切换 HDR 时实时显示/隐藏；默认「自动 ToneMapping」。
- 设置页和截图共用 Windows 活动显示路径的颜色模式判断。以 Windows SDK 的 `activeColorMode` 为准（SDR = 0，WCG = 1，HDR = 2），旧系统才回退到高级颜色标志。验证 DXGI 采集时使用与应用一致的 PerMonitorV2 DPI 模式，核对实际纹理格式。
- 两种模式：
	- 自动 ToneMapping：以系统「SDR 内容亮度」为白点归一化，超出 SDR 白的高光用 BT.2390 EETF 平滑压缩，输出 8-bit SDR。
	- 高对比度像素保存：文件存 AVIF 10-bit BT.2100 PQ。
- 选 HDR 保存但输出格式不是 AVIF 时弹窗询问是否切到 AVIF；拒绝则模式退回 ToneMapping；之后在 Output 页把格式改离 AVIF 也自动退回 ToneMapping。
- 界面（框选页、编辑器、预览卡片、贴纸、剪贴板）统一显示 ToneMapping 后的 SDR，只有保存的文件是真 HDR。
- 标注合成：标注层单独渲染成带 alpha 的 SDR 图层，按 SDR 白点转线性光叠加到 HDR 原图；马赛克/模糊在 HDR 浮点数据上重算。
- 预览卡片存活期间保留 FP16 数据，后续编辑器 / 贴纸 / 另存为继续保持 HDR。
- 滚动截图也采集 HDR：匹配与悬浮物去除在 SDR 帧上算，位移与遮罩同步应用到 FP16 帧拼接 HDR 长图。
- 混合显示器：HDR 屏用 DXGI DuplicateOutput1 FP16 采集，SDR 屏照旧 GDI，跨屏时 SDR 区域按 HDR 屏 SDR 白点转线性光合并。
- DXGI 只在 `LastPresentTime` 和 `AccumulatedFrames` 均非零时更新桌面缓存。首次采集可能只有鼠标更新，等不到桌面帧时保留本次 GDI 画面。
