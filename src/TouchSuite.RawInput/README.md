# TouchSuite.RawInput

Windows Raw Input / HID 输入封装库，面向触摸屏、手写笔、鼠标和键盘输入场景。

## 安装

```powershell
dotnet add package TouchSuite.RawInput
```

## 目标框架

- `net462`
- `net6.0-windows`
- `net10.0-windows`

## 功能

- 枚举并解析 HID 触摸、手写笔与数字化器设备
- 读取接触坐标、接触尺寸、压感、Contact Identifier 与接触数量
- 多触点帧解析与跨帧触点跟踪
- 物理鼠标与触摸提升鼠标报文识别
- Raw Keyboard 输入读取
- 独立 Raw Input 输入线程与跨进程共享环形缓冲区

## 基本用法

```csharp
using TouchSuite.RawInput;

InputThread.ItemSink = item =>
{
    if (item.IsMouse)
    {
        // 处理鼠标事件
    }
    else if (item.Frames != null)
    {
        // 处理 HID 触摸/手写笔帧
    }
};

if (!InputThread.Start(hwnd, registerMouse: true, out string detail, out var devices))
{
    Console.Error.WriteLine(detail);
}
```

Raw Input 需要窗口消息循环。WPF 可通过 `WindowInteropHelper` 获取窗口句柄；WinForms 可使用控件的 `Handle`。

## 项目地址

https://github.com/PrefacedCorg/TouchSuite

## 许可证

[MIT](https://github.com/PrefacedCorg/TouchSuite/blob/main/LICENSE)
