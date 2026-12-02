# 图像显示测试

`ImageViewerDisplayTest.exe <输出目录绝对路径>` 执行完整显示测试，保留原有大图、结果绘制和导出检查。

`ImageViewerDisplayTest.exe <输出目录绝对路径> --gray16-only` 仅检查3×1的16位灰度图与1×1的8位颜色图：灰度0、32768、65535显示为0、128、255；颜色保持BGR到Bitmap的原有顺序；输入矩阵像素保持不变。该模式不创建大图和Mask，不加载模型。

两种模式都须在独立不可见Desktop与Job中运行。输出目录内的`result.json`记录模式、各项结果和异常；退出码0为通过，1为失败，2为参数错误。最小模式的检查键为`gray16_display`、`color8_display`。

最小模式可通过本目录的`run_isolated.py`运行；`--capture-module`指定离线截图技能现有的`scripts/capture.py`，输出目录须已存在且没有旧结果。运行器复用技能的Desktop和Job，等待30秒内结束，并在`process.json`记录PID、退出码和清理结果。

```text
python -B Test/ImageViewerDisplayTest/run_isolated.py --capture-module <技能目录>/scripts/capture.py --exe Test/ImageViewerDisplayTest/bin/x64/Release/ImageViewerDisplayTest.exe --output <输出目录绝对路径>
```
