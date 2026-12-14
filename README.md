# LightOCR

轻量级本地 OCR 工具，基于官方 PP-OCRv6 medium 检测与识别模型和 ONNX Runtime，所有识别在本地 CPU 完成，图片不会离开你的电脑。

## 特性

- 🖼️ 支持打开图片、粘贴图片、拖入图片
- 📷 截图识别
- ⚡ CPU 本地推理，无需 GPU
- 📋 自动复制识别结果
- 🖥️ 托盘常驻，全局快捷键截图

## 快速开始

从 [Releases](../../releases) 下载最新便携版，解压后运行 `LightOCR.exe` 即可。

## 2.1.0 使用说明

### 截图

- 默认按 **Alt+Shift+O** 或点击“截图识别”。按住鼠标左键拖动，松开后识别选区。按 Esc、右击或框选不足 6 × 6 像素都会取消本次截图。
- 默认冻结按下快捷键时的画面。要识别松开鼠标时的内容，在“设置 → 截图”中关闭“按下快捷键时冻结屏幕画面”。
- 新版默认用 Rust 原生窗口框选。跨屏选择按物理像素计算，尺寸标签留在起始屏幕。窗口初始化失败时会尝试 WPF。如果框选显示异常，可以在“设置 → 截图”中勾选“使用兼容截图窗口（WPF）”。

### 粘贴与常驻

- 在其他截图软件中复制图片后，切到 LightOCR 按 **Ctrl+V** 即可识别。结果框有焦点时，普通文字仍可直接粘贴编辑。也可点击“粘贴图片”、右击图片预览区域或使用托盘菜单“识别剪贴板图片”。
- 希望留在其他软件内操作时，可在设置中启用剪贴板识别全局快捷键，建议组合为 **Alt+Shift+V**，默认关闭。全局快捷键不能设置为 Ctrl+V。
- 支持剪贴板 PNG、JPEG、DIB、DIBV5、位图以及从资源管理器复制的图片文件。连续提交时只显示最新任务的结果。如果识别过程中又复制了其他内容，自动复制会跳过，文字仍可在主窗口找到。
- 运行新版前请先在托盘中退出旧版。使用便携版时，可以在退出程序后将 1.0.1 或 2.0.0 文件夹中的 `data` 复制到 2.1.0 文件夹内以沿用设置和历史。
- 关闭主窗口后仍可用快捷键截图。从托盘菜单选择“退出”可完全关闭程序。
- 默认在后台加载 medium 模型。空闲 10 分钟后释放模型，下次按下截图快捷键时开始重新加载。需要频繁截图时，可在设置中关闭空闲释放。
- 新配置在逻辑处理器数达到 12 时默认使用 8 个推理线程，否则最多使用 4 个。已有配置沿用保存的线程数。
- 便携版根据程序旁的 `portable.flag` 使用 `data` 目录，安装版使用 `%LOCALAPPDATA%\LightOCR`。1.0.0 便携版的设置保存在后者，需要沿用时可在退出程序后把 `settings.json` 复制到便携版的 `data` 目录。
- 识别历史默认关闭。开启后在上述目录的 `history.json` 中以明文保存最近 50 条识别文本，不保存图片。关闭只停止新增，可在退出程序后自行删除已有历史。

## 开发

主窗口使用 WPF。默认截图选区通过独立线程运行 Win32 消息循环，冻结快照仅存放在原生位图中，选区确认后再复制对应像素到托管数组。实时模式只抓取最终选区。Rust 动态库 `LightOCR.Platform.dll` 负责 Win32 剪贴板读写、WIC 解码、缩略图、桌面抓图、DPI 查询和快捷键注册。识别沿用 C++ 引擎的原始分辨率输入，仅在界面预览时缩小图片。

准备 .NET 8 SDK、Rust stable（`x86_64-pc-windows-msvc`，Cargo 加入 PATH）、MSVC 2022、CMake、ONNX Runtime 1.21.0 x64，以及 `models/onnx_medium` 下的两个模型和字典。

```powershell
cmake -S src/LightOCR.Native -B src/LightOCR.Native/build -A x64 -DONNXRUNTIME_DIR="$PWD/runtime/onnxruntime/onnxruntime-win-x64-1.21.0"
cmake --build src/LightOCR.Native/build --config Release
cargo test --manifest-path src/LightOCR.Platform/Cargo.toml --locked
dotnet build LightOCR.sln -c Release
dotnet run --project tests/LightOCR.App.Tests -c Release --no-build
dotnet run --project tests/LightOCR.IntegrationTests -c Release --no-build
.\eng\package.ps1
ISCC.exe installer/LightOCR.iss
```

构建应用时 MSBuild 会自动运行 Cargo 并复制 Rust DLL。生成安装程序需 Inno Setup 6。以下集成检查需分别运行。

- 在应用回归命令末尾追加 `-- --desktop-smoke`，在交互桌面临时注册并释放 Ctrl+Alt+Shift+F22，并用纯色窗口验证抓屏。
- 追加 `-- --clipboard-smoke`，在独立的 Windows 窗口站验证剪贴板格式、主窗口 Ctrl+V、中文 OCR、连续提交以及自动复制保护。若无法创建隔离窗口站，测试会退出，避免更改当前用户的剪贴板。
- 追加 `-- --overlay-smoke`，在交互桌面短暂显示测试窗口和截图遮罩。自动向本进程的原生窗口发送拖选、松开和取消消息，验证冻结与实时模式的像素差异、取消及再次截图、屏幕中文字识别，不保存桌面图像。

## 比对识别结果

本地需要 Python、Pillow 和两张样图 `tests/ChineseTests/ChineseTests.png`、`tests/TestAssets/test_ocr.png`。使用相同的 medium 模型分别加载旧版和新版 DLL，比对文字、顺序、置信度、坐标及图像尺寸，排除计时字段。

```powershell
$baseline = Join-Path $env:TEMP "lightocr-medium-baseline.json"
python eng/compare_medium.py publish/LightOCR-1.0.0-win-x64/LightOCR.Native.dll --record $baseline
python eng/compare_medium.py src/LightOCR.Native/build/Release/LightOCR.Native.dll --threads 4 --verify $baseline
python eng/compare_medium.py src/LightOCR.Native/build/Release/LightOCR.Native.dll --threads 8 --verify $baseline
```
