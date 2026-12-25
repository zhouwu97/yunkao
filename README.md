<div align="center">

<img src="src/YunKao.App/Assets/AppIcon.png" width="96" alt="融智云考图标">

# 融智云考桌面版

把云考上的练习题存到本机，导出成能直接打印的 PDF 或 Word。

[![预发布](https://img.shields.io/github/v/release/zhouwu97/yunkao?include_prereleases&label=%E9%A2%84%E5%8F%91%E5%B8%83&color=7c5cff)](https://github.com/zhouwu97/yunkao/releases)
[![稳定版](https://img.shields.io/github/v/release/zhouwu97/yunkao?label=%E7%A8%B3%E5%AE%9A%E7%89%88&color=2f5bd3)](https://github.com/zhouwu97/yunkao/releases/latest)
![平台](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078d4)

[下载](https://github.com/zhouwu97/yunkao/releases) · [怎么用](#怎么用) · [常见问题](#常见问题) · [更新记录](docs/releases)

<img src="docs/images/app-history.png" width="820" alt="历史记录页">

</div>

## 功能

- 软件里自带云考网页。登录后打开一套练习题，点“开始提取”，它会一题一题保存并自动翻页，中途可以暂停或停止。
- 导出 PDF、Word、Markdown、TXT。导出时按课程、题型、题干和选项去重，优先保留平台原答案。PDF 和 Word 的正文按题型、章节排序。PDF 首页附可点击的题型、章节两级目录，阅读器侧栏也有书签。PDF 按试卷排版：选择题答案填在括号里，填空题答案写在横线上，公式、图片和代码缩进照原题保留。
- 勾选“练习版”会把答案和解析挪到最后，计算题、简答题留出作答区，适合打印出来做。
- 有些题没有答案，可以在设置里填自己的 AI 接口让它补上。补出来的答案会标明是 AI 给的，格式和原题答案一致。默认不开。
- 每次提取的题目都会存进历史记录，以后可以接着提取，或者重新导出。

## 导出效果

答案版：

<p align="center"><img src="docs/images/pdf-answer.png" width="900" alt="答案版 PDF"></p>

练习版（左边是题目和作答区，右边是末尾的参考答案）：

<p align="center"><img src="docs/images/pdf-practice.png" width="720" alt="练习版 PDF"></p>

<sub>图里的题目是测试用的演示数据。</sub>

## 怎么用

1. 在 [Releases](https://github.com/zhouwu97/yunkao/releases) 下载 `yunkao-desktop-…-windows-x64.zip`，整个解压到一个文件夹，运行里面的 `YunKao.App.exe`。别只把 exe 拷出来，它要用同目录下的其他文件。
2. 在工作台的网页里登录云考（学校代码是 `u101441`），进到某一套练习题，点左边任务卡上的“开始提取”。首页任务卡的“提取速度”可随时切换。默认“快速”读完即翻页，“标准”每题至少停留 0.45 秒，“慢速”至少 1 秒。软件会记住上次选择。所有档位都会等待下一批题加载。
3. 每组练习读完后会自动暂停。在网页里选好其他章节或练习，点“继续提取”，新题会追加到同一任务，重复题会跳过。全部选完后点“结束提取”。
4. 提取中、暂停时或结束后都可以点“PDF”或“DOCX”导出。Markdown 和 TXT 在“更多”里。要不带答案的版本就勾上“练习版”。
5. 只想导出部分题目时，点任务卡上的“按章节、题型导出…”。两栏都能多选，保留其中一栏全选就只按另一栏筛选。右侧显示所选章节中各题型的题数。例如，章节选第一章和第二章，题型只选判断题，就会把这两章的判断题导出到同一份文件。选好格式，核对导出按钮上的题数后点击即可。

<details>
<summary>其他说明</summary>

- 暂停后可以继续；停止后已经存下的题目照样能导出。重新进到练习页点“继续提取”，会接着上次的位置。
- 切到设置、历史页不会打断提取。“新建提取任务”和“移出工作台”会先把当前的题目存进历史。
- 历史记录能按课程名或题库链接搜，导出记录能按文件名、路径或格式搜，两页都可以按 `Ctrl+F`。
- 筛选范围以打开窗口时已保存的题目为准。缺少章节信息的旧题库仍可按题型筛选。要获取网页提供的章节，请新建任务重新提取。
- 内置网页的快捷键：`Ctrl+L` 改地址，`Ctrl+R` / `F5` 刷新，`Alt+←` / `Alt+→` 后退、前进。
- 设置里能换主题、窗口材质和透明度，也能关掉动画。
- 启动时发现新版本会弹窗显示更新内容，可以立即更新、稍后提醒或跳过此版本。也可以在“设置 → 软件更新”里点“下载并更新”。GitHub 和 Gitee 都有同版安装包时，程序会先测速，再从较快的一站下载。大文件最多同时下载 16 个分块，遇到限流会降低并发数。下载完成后会校验 SHA256。
- 检测到代理时，下载默认遵循系统代理设置。代理可能加快下载，实际速度取决于线路质量。想直连时，取消勾选“按系统代理设置下载”。

</details>

<p align="center"><img src="docs/images/app-settings.png" width="720" alt="设置页"></p>

## 运行环境

- Windows 10 1809 及以上的 x64 系统，推荐 Windows 11。
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)（Windows 11 已自带），用于内置网页。
- 发布包里已经带了 .NET 运行库和 Python Worker，不用另装 Python。

## 常见问题

<details>
<summary>导出 PDF 要装 Office 吗？</summary>

不需要。程序先把题目排成网页，再让电脑上的 Edge 或 Chrome 在后台打印成 PDF。Edge 刚下完更新、还没重启时打印会失败，这时会改用 Chrome；两个都用不了才会去调 Word 或 WPS。

</details>

<details>
<summary>导出时提示“无法覆盖已存在的文件”</summary>

同名的 PDF 还开在 WPS 或浏览器里。关掉再导出，或者换个文件名。

</details>

<details>
<summary>提取到第 15、30、45 题时等待加载</summary>

练习页会分批加载题目。已经加载的题目会用网页自带的滑动控件逐题切换，确认题号和内容后再读取。控件不可用时会自动改用“下一题”按钮。卡在批次末尾时，程序会尝试退回上一题一次，让网页重新加载下一批。等待 30 秒仍无法翻页时会保留进度并暂停。网页恢复后，点击“继续提取”即可。

</details>

<details>
<summary>AI 补答案会把题目发出去吗？</summary>

任务卡上有“AI 自动补答”开关，默认关闭。点开关旁的齿轮可以配置接口地址、API Key 和模型。开启后会先收集题目，在暂停或导出答案时开始补答，关闭后已排队的补答会继续。任务卡和设置页共用同一个开关。

填好接口地址和 API Key 就可以点“查询模型”。在展开的列表里点击模型名称即可选中，也可以输入关键词筛选。接口不提供列表时可点“手动输入”。选择会自动保存，新 Key 需要单独点“保存”才会用于补答。

只想在导出前补答时，无需打开自动补全。暂停提取后，在任务卡的导出区点“AI 补全答案”，核对题数、接口和模型后点“开始补全”。已保存的题库也可以从历史记录恢复后这样操作。导出区会显示剩余题数和失败原因，点“AI 重试补答”只会重试仍缺答案的题。

手动和自动补全都只为缺答案或答案写着“略”等占位语的题目作答。服务商会收到待答题、课程和章节，以及从当前任务中匹配的最多 3 道相关平台原题、选项、答案和解析。优先参考同章内容，AI 补答不会作为原题依据。置信度是模型自评，不能用来计算实际正确率。选项不完整的选择题会提示重新提取。已有答案和有效解析会保留。

设置里的“同时答题数”可选 1 到 10，默认 3，改动立即生效。补答会先试答一题，成功后才按这个数量并发。请求失败只自动重试一次。第一题失败、认证失败、余额不足、找不到模型，或连续 3 题遇到限流、超时、服务商故障时，整批补答会停止并提示原因，题目会保留，处理后可手动重试。内容相同的题会直接沿用已有答案。补答途中更换 AI 后，还没发出的题会使用新配置。

提取暂停时，AI 仍会继续补答。点击导出会固定已保存的题目范围，包含答案的文件会等待这批题的补答结束后再生成。点击“取消等待，继续补答”只会取消本次导出。如有请求失败，导出提示会标明缺答案的题数。

可读取的公式以 MathML 文字发送。开启“允许发送题目图片”后，普通图片也会发给服务商。接口可能收费，AI 答案请自行核对。

作图题补答会同时请求文字说明和静态 SVG 示意图。通过格式检查的图会嵌入 HTML、PDF 和 Word，未返回图或检查未通过时保留文字。图形内容仍需核对。旧 AI 答案中“画出铁碳合金相图”这道题可直接重新导出，使用内置的铁–渗碳体示意图。

同一批里内容相同的题只请求一次。AI 答案会存在本机，以后遇到相同题目直接沿用，不再请求。题干里的数字、大小写、正负号或图片有任何不同，或者更换了模型、教材，都会重新作答。对答案不放心时，点导出区的“重新作答 AI 补的答案”，完成后可以对比新旧答案。平台原有答案不会被改动。

在设置的“教材与课件”中可以导入 PDF、DOCX、PPTX、TXT 和 MD。补答时会查找相关段落，和题目一起发给 AI，答案附上书名和页码。引文会和原文核对，对不上的不显示。“有资料引用”只说明答案引用了资料，不代表答案一定正确。扫描件要先做文字识别。

需要查网页时，在“补答时查阅资料”中选“教材课件和网页”，并填写自己的 Tavily Key。作图、相图等依赖数据的题会直接搜索，其他题只在 AI 表示依据不足时搜索。课程名和检索词会发送给 Tavily。

</details>

<details>
<summary>以前导出的 Word 公式空白怎么办？</summary>

在历史记录里恢复题库，直接重新导出 DOCX。本机安装了带公式转换组件的 Word 时，程序会将带 MathML 的公式转为可编辑的 Word 公式，其他情况使用内嵌图片。若 Word 仍显示空框，可切换到打印布局，或导出 PDF 核对。

</details>

<details>
<summary>账号密码和题目存在哪？</summary>

勾了“记住密码”的话，密码和 API Key 存在 Windows 凭据管理器里，只会填进云考的登录页，不会写进配置文件、导出文件或日志。

| 内容 | 位置 |
| --- | --- |
| 账号名、导出和外观设置 | `%APPDATA%\YunKaoDesktop\settings.json` |
| 提取历史和题目 | `%LOCALAPPDATA%\YunKaoDesktop\yunkao.db` |
| 导出的文件 | “文档”文件夹，或者你在设置里指定的位置 |

程序需要联网访问云考网站和题目图片，开了 AI 的话还会访问 AI 接口。选择查网页后，还会访问 Tavily 和搜到的公开网页。题目和设置都只存在本机。

</details>

## 声明

这个软件是免费的，导出的文件上也印了“免费获取、请勿倒卖”。如果你是花钱买的，去退款吧。只在 GitHub [zhouwu97/yunkao](https://github.com/zhouwu97/yunkao) 发布。

---

## 开发

<details>
<summary>从源码运行</summary>

需要 .NET SDK 10.0.400（见 `global.json`）、Python 3.11+ 和 WebView2 Runtime。在仓库根目录执行：

```powershell
python -m pip install -r requirements.txt
dotnet restore YunKao.sln
dotnet run --project src/YunKao.App/YunKao.App.csproj -c Debug -p:Platform=x64
```

没打包 Worker 的话，应用会直接用 `python worker/worker_main.py`。也可以先把 Worker 打包：

```powershell
python -m pip install pyinstaller
powershell -ExecutionPolicy Bypass -File tools/build-worker.ps1 -PackageForApp -OneFile
```

桌面程序在 `src/YunKao.App`。根目录的 `main.py` 和 `ui/` 是以前的 PySide6 版本，留着没删。

</details>

<details>
<summary>测试和打包</summary>

```powershell
python -m pip install pytest
dotnet test src/YunKao.Tests/YunKao.Tests.csproj --configuration Debug
python -m pytest tests -q
node --test tests/bridge.test.js
```

最后一条要装 Node.js。这些测试用的是本地样例，改了提取逻辑最好还是登录真实网站试一遍。

打发布包（要在 PowerShell 里跑，Git Bash 的 `tar` 处理不了盘符路径）：

```powershell
powershell -ExecutionPolicy Bypass -File build_unified_bundle.ps1
```

脚本按根目录的 `VERSION` 定版本号，跑测试、构建 Worker 和界面，再用打好的 Worker 把各种格式都导出一遍，最后生成 `dist/yunkao-desktop-v<版本号>-windows-x64.zip`。

</details>

<details>
<summary>目录结构</summary>

| 目录 | 用途 |
| --- | --- |
| `src/YunKao.App` | WinUI 3 界面、内置网页、提取流程 |
| `src/YunKao.Core` | 设置、历史记录、任务状态、AI 接口 |
| `worker` / `modules` | 题目解析和导出（Python） |
| `tests` / `src/YunKao.Tests` | 测试 |
| `tools` | 打包、冒烟测试等脚本 |

玻璃效果可以单独跑 `.\tools\run-glass-demo.ps1` 看，做法记在 [liquid-glass-study.md](liquid-glass-study.md)。其他检查记录：[PROJECT_AUDIT.md](PROJECT_AUDIT.md)、[ui-validation-report.md](ui-validation-report.md)。

</details>
