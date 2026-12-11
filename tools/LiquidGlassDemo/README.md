# 液态玻璃独立 Demo

验证问题：同一个曲面是否能同时控制轮廓、法线、背景／文字折射和高光，并在慢拖、快甩、反向、松手后连续变化？

运行：

```powershell
.\tools\run-glass-demo.ps1
```

左侧在网格、文字和插画上拖动长透镜；右侧使用主程序的真实卡片、按钮和输入框。按住空白处，整块玻璃和正文小幅跟手，速度产生拉伸和弯曲，松手回到原位。卡片/按钮位移上限 12/4 DIP，增益 0.18。点“自动演示”可重复观察移动透镜的输入轨迹。磨砂、仅模糊、深色与减少动画只改变演示内存状态，不读取或保存主程序设置。

右侧“测试按钮”静止时保留普通底色，按住后光学表面逐渐鼓起为胶囊透镜，采用左侧 `LiquidLensPreset` 的折射、色散和透明度；文字保持清晰，松手恢复普通按钮。透镜曲率与是否采样前景文字独立，背景取样仍锚定场景。`PressLens` 只在 GPU 材质就绪后隐藏普通底色；缺少独立场景或开启减少动画时保留普通反馈。“仅模糊对照”和“磨砂”同时作用于左右演示，可在相同按压形状下比较真实折射与普通背景采样。

真实按压、同形状折射对照、松手单次点击、拖动取消点击、减少动画、键盘与文本编辑验证：

```powershell
python tools/LiquidGlassDemo/capture-button.py <Demo进程ID> build/button-lens-native
```

脚本使用系统鼠标事件及当前可见窗口截图；对照开关通过 UIA 设置。切换其他控件可能取消原生按钮激活，因此正常松手点击与长按中的材质对照分开验证。GPU Probe 另以相同轮廓比较折射开关的像素，避免把尺寸变化当成折射证据。

主程序与 Demo 通过共享的 `LiquidGlassToggleStyle` 启用 `UseLensOptics`，轨道在可见层和折射源中都保持完整、不透明的绿色。速度拉伸、水平滞后弯曲和垂直拉动各自使用弹簧；反向、松手和重新按住时保留状态与速度。着色器从同一变形曲面计算轮廓、法线和折射，高光跟随实际指针。静止按住时停在 52×32 DIP，动态弯曲和能量逐渐归零；松手期间的光学层随余下回弹淡出，普通白色滑块恢复。设置页六个开关继承此样式，减少动画与实体材质仍走原有回退；“仅模糊对照”仅由 Demo 提供。

```powershell
python tools/LiquidGlassDemo/capture-toggle.py <Demo进程ID> build/switch-lens-native --compare-optics
```

脚本保存开启状态下的真实长按，并以两次同位置长按比较折射开／关，输出原始窗口截图及开关局部裁图。GPU Probe 验证饱和绿色、轨道边界折射、滞后弯曲及其反向，运动测试覆盖速度差异、反转、松手回摆和静止停止调度。点“自动演示”时，右侧开关使用与轻点相同的“原端鼓起、移动、另一端收回”时序。

录制实际鼠标拖动与松手回弹，输出原始帧、真实捕获时间及 3 倍显示的 GIF：

```powershell
python tools/LiquidGlassDemo/capture-toggle-motion.py <Demo进程ID> build/switch-motion-native
```

加 `--tap` 录制真实鼠标双向轻点；`--toggle-id=<AutomationId>` 可指定放大 Demo 或正式设置页中的开关。

保存按压、拖动和释放阶段的原生渲染图与弹簧状态：

```powershell
.\tools\run-glass-demo.ps1 -Capture
```

输出在 `build/liquid-glass-demo-captures/`，自动演示结束后关闭窗口。`motion.json` 记录移动透镜的位置、按压、拉伸和弯曲；`native-motion.json` 与卡片、按钮各六张图片记录跟手、释放、回弹和减少动画。自动捕获由模型驱动；真实鼠标的输入路由仍需在原生窗口中验证。像素验证使用同一份生产着色器：

```powershell
dotnet run --project tools/GlassProbe/GlassProbe.csproj -c Release -- build/glass-probe
```

参考为 [FlutterLiquidglass](https://github.com/zhouwu97/FlutterLiquidglass/tree/2c281279bdde506d65a035442638a90c031bd593)。这里采用 Win2D / Direct2D / ComputeSharp 的本地像素着色器，不运行 Flutter，也不使用 WebView 画玻璃。许可证随 Demo 的 `Assets/GlassNotices/` 分发。

开关按住时转为液态玻璃，左右拖动连续改变轨道颜色，松手提交状态并恢复普通滑块。真实输入脚本 `capture-toggle.py` 检查预览期间状态不提前提交、左右拖动、取消、键盘和 UIA。
