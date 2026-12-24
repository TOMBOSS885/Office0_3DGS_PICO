# Gaussian Room · Unity 编辑器预览

用 Unity 6000.3.24f1 打开本工程，双击 [GaussianRoom 场景](Assets/Scenes/GaussianRoom.unity)。在 Game 视图点击 Play，点击画面后拖动鼠标转头。WASD 移动，Q / E 下降和上升，Shift 加速，滚轮前后移动，F 完整取景，R 复位，H 隐藏提示。

## 更换文件

1. 在 Unity 顶部选择「3DGS → 选择 PLY 文件并加载…」。编辑模式会将外部文件复制到 [数据目录](Assets/Office0/Data)，Play 模式只临时加载。导入期间大文件可能让编辑器暂停数秒。
2. 也可以将单个新文件拖进 Project 面板下的 Assets。场景中只有一个 Gaussian Viewer 且 Auto Load Single Import 打开时，新模型会自动显示。对已有资源可右键选择「3DGS → 在当前场景加载」，或拖到 Gaussian Scene 的 Cloud。
3. 单文件不提供可靠的地面朝向或实际单位。默认按 Flip Y 读取，其他坐标约定可改 Axis、Transform 旋转和统一缩放。完整取景后可沿视线向前移动进入室内。换文件时不沿用 Office 0 的位置标定和范围限制。
4. 新模型调好后，关闭 Auto Frame New Files，调整 Spawn Point 的世界坐标和朝向，在 XR Origin 的 Room Navigation 里设定移动范围。可将 Staged Cloud 指定为新文件，并将 Example Alignment 置空或改为自己的对齐对象。保存场景后再次打开。

只需一个非压缩 3DGS PLY。支持 binary_little_endian 和 ASCII，属性按名字匹配，球谐阶数 0 至 3。默认上限 300 万个高斯，由导入器的 Vertex Limit 控制，实际容量还取决于设备。需要 x/y/z、f_dc_0…2、各阶 f_rest_*、opacity、scale_0…2、rot_0…3。旋转四元数按 wxyz 排列，尺度为 log 值，透明度为 logit。普通点云、网格 PLY、压缩 PLY、SPZ、PT 不适用。

## 工程结构

- [PLY 解析](Assets/Office0/Runtime/GaussianPly.cs) 与 [编辑器导入](Assets/Editor/GaussianCloudImporter.cs) 分离。运行时可调用 GaussianViewer.OpenFile(path) 读取有权限访问的本地路径，或用 Load(cloud, true) 切换已有资源。
- [渲染组件](Assets/Office0/Runtime/GaussianViewer.cs) 负责显存、视锥筛选和深度排序。[着色器](Assets/Office0/Shaders/OfficeGaussian.shader) 按每只眼的投影计算高斯椭圆和颜色。双眼共享中心视角的排序，近距离透明交叠可能有误差。Splat Budget 为 0 时不限制数量，非零时对可见集采样，可能有空洞。SH Degree 限制实际使用的最高阶数。
- [移动组件](Assets/Office0/Runtime/RoomNavigation.cs) 负责桌面和 XR 输入。模型本身不提供碰撞体，当前移动范围只约束软件移动，不限制真实头部跟踪。
- [示例标定](Tools/ExamplePose.json) 仅在首次创建示例场景时使用，已写入场景。加载新模型无需读取该文件或任何相机轨迹。
- [桌面渲染验证](Evidence/room.png) 与 [另一份文件取景](Evidence/alternate-fit.png) 来自编辑器。项目包含 PICO Integration SDK 3.4.0、XRI 3.3.2、Built-in 管线和 Android PICO XR Loader。已完成本地 Android 测试构建和启动。

## PICO 独立版

在工程根目录用 PowerShell 运行 `./Tools/Build-LocalTest.ps1 -BuildNumber 4 -DualInput`，可复现第 4 版的构建配置。后续更新请递增版本号。脚本将保存到磁盘的工程复制到 Builds 下单独编译，使用标准 Android 调试签名。不要在原工程直接调用 RoomAndroidBuild.BuildLocalTest，因为它会改写构建副本的场景。若 Unity 不在默认位置，可传入 -UnityEditor 指定 Unity.exe。

原始 PLY 和桌面完整画质保留。Android 构建时按空间分组，对高对比度区域保留单独的高斯，使用零阶颜色及中等固定注视点渲染。Office 0 的清晰版为 73,157 个高斯，每眼 1360 × 1360。图像仍可能比桌面版柔和。双输入选项允许头显在手势模式下打开应用，虚拟移动使用手柄。实测帧率记录是每三秒的应用帧率均值。

Gaussian Viewer 中的 Mobile Cell Width、Mobile Discard、Detail Threshold、Merged Spread 和 Mobile Eye Scale 分别控制合并宽度、透明度下限、颜色标准差阈值、合并后尺度和渲染分辨率。调整后保存场景再构建。将 Mobile Cell Width 设为 0 会保留完整版渲染路径，PICO 4 Pro 上可能严重卡顿。

## 头显验证范围

当前针对 PICO 4 Pro 预设 Android API 29、IL2CPP、ARM64、Activity、Vulkan、Multiview 和 72 Hz 目标。左摇杆平移，右摇杆左右分段转向、上下升降，右手 A 键复位。本地测试脚本使用 Android 调试签名。请勿用于正式发布。

参考 [PICO Integration SDK](https://github.com/Pico-Developer/PICO-Unity-Integration-SDK)、[官方 3.4.0 Skills](https://github.com/Pico-Developer/PICO-Unity-SDK-Skills/tree/3.4.0)、[XR 场景](https://developer.picoxr.com/document/unity/create-an-xr-scene/)、[Multiview](https://developer.picoxr.com/document/unity/multiview-rendering/)、[Unity 双目着色器](https://docs.unity3d.com/6000.0/Documentation/Manual/SinglePassInstancing.html)。
