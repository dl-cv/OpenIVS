# 完整推理结果导出

两个控制台测试程序提供相同的独立命令：

```text
dlcv_infer_cpp_test.exe export-result <模型路径> <图片路径> <输出JSON绝对路径> [设备编号]
DlcvCSharpTest.exe export-result <模型路径> <图片路径> <输出JSON绝对路径> [设备编号]
```

设备编号默认为0。模型使用正式API加载，阈值固定0.5，开启Mask。图片使用原位深解码，灰度保持单通道，BGR/BGRA转换为RGB后送入模型。该命令会执行真实模型推理，按任务安排串行运行。

输出位置使用任务工作目录中已存在的目录。已有同名JSON或对应Mask文件时拒绝执行；各文件写入使用独占新建。报告记录模型信息、推理参数、实际输入尺寸、通道、矩阵类型和全部结构化结果。每个非空Mask另存为`<报告文件名>.mask-<图片序号>-<对象序号>.bin`，从第一行到最后一行连续保存有效像素字节，去掉行尾填充，保留原始类型与数值。报告中的`mask.file`为相对文件名，`pixel_count`为字节数。异常时保留已写入文件供排查，改用新的报告文件名重跑。

同一语言内比较`sample_results`的全部字段，排除`mask.file`文件名后，再逐字节比较对应`.bin`。原始TIFF与Core映射PNG使用同一带`ImagePreprocess`的模型；旧RGB回归使用同一图片、同一模型分别运行旧SDK和新SDK。`input`与模型加载信息分别记录，不作为像素推理结果相等的比较字段。两种语言各自进行对照，不要求跨语言字段表示完全一致。

统一比较入口：

```text
python -B Test/compare_export_results.py <第一份报告JSON> <第二份报告JSON> --output <新的比较报告JSON>
```

该脚本比较推理参数、全部结果字段以及对应Mask的全部有效字节，核验每个文件字节数与报告一致。比较报告包含对象数、Mask数和差异位置；完全相同退出0，存在差异退出1。已有比较报告拒绝覆盖。

C#在`finally`中释放全部结果Mask，并通过`using`释放输入、转换图和模型；C++使用Mat、结果容器与Model的作用域析构释放对应资源，独占文件句柄在正常或异常路径均关闭。

## 混合子模型流程

`mixed_model_input.json`按现有节点端口与连线格式，依次连接原图输入、旧实例分割模型、非线性实例分割模型及返回结果。模型节点透传原始图像，最后只返回非线性节点结果。通过以下命令复用测试平台现有打包器，把两个已生成DVT原样嵌入新的DVST；不执行加密或推理。

```text
python -B Test/prepare_mixed_model_input.py --packer <测试平台源码>/test_backend/utils_dvs_pack.py --legacy-model <旧模型.dvt> --nonlinear-model <非线性模型.dvt> --output <工作目录>/mixed.dvst
```

准备程序调用既有`pack_dvs_objects`并通过`read_dvs_objects`读回检查完整字节。对该DVST使用上述`export-result`，同一语言分别输入原始TIFF和Core映射PNG，再调用统一比较脚本。首个模型节点为`id=2/order=2/model_path=legacy.dvt`，预期汇总模型信息的`pipeline`没有`ImagePreprocess`；第二个模型节点为`id=3/order=3/model_path=nonlinear.dvt`，其实际加载信息应包含该模块。最终运行时读取`GetDvsModelInfo`可核对两个子模型的信息与顺序。
