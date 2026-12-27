# ChatFerry · 微信 ⇄ QQ 聊天记录互转

一个 Windows 桌面应用：把微信或 QQ 的聊天记录**多选 → 打包成合并转发记录 → 跨应用转发**到另一个应用，
并让转发出去的记录**继承目标软件当前账号的昵称和头像**。支持在设置里开关**开机自启**。

- 平台：Windows 10 / 11（net10.0-windows，WPF）
- 依赖：**零 NuGet 依赖**，可完全离线编译
- 语言：C# / .NET 10，附一个 Python 3 的微信桥接脚本

---

## 界面与使用流程

主窗口三栏：

```
┌──────────────┬────────────────────────┬──────────────────┐
│ 来源应用      │ 聊天记录（多选）          │ 打包结果           │
│ 微信 / QQ     │ [✓] 张三 09:30 内容…     │  标题 / 条数        │
│ 会话列表       │ [ ] 李四 09:35 内容…     │  逐条预览           │
│ 群聊 / 好友    │ [✓] 王五 09:40 内容…     │ ─────────────    │
│              │                        │ 转发目标            │
│              │ 全选 · 清空 · 打包并准备转发│  微信/QQ + 会话     │
│              │                        │  ☑ 继承昵称和头像     │
│              │                        │  [跨应用转发到 QQ]   │
└──────────────┴────────────────────────┴──────────────────┘
```

步骤：

1. 左上选择**来源应用**，点会话 → 中间列出该会话的消息。
2. 在中间列表**勾选**要转发的消息（可全选）。
3. 点**「打包并准备转发」** → 右侧生成合并转发记录（标题、条数、逐条预览）。
4. 右侧选择**转发目标**（微信或 QQ）与目标会话，确认「继承当前软件的昵称和头像」。
5. 点**「跨应用转发到 …」**。发送结果（真实合并转发卡片 / 文本降级 / 模拟）会在底部状态栏写明。

> 这个多选打包界面是**应用自己的窗口**，不是去改微信/QQ 原生的多选转发菜单。

---

## 客户端桥接

应用不直接逆向客户端，而是通过两个成熟的本地桥接对接：

| 应用 | 桥接 | 默认地址 | 说明 |
|---|---|---|---|
| **QQ** | OneBot 11 HTTP API | `http://127.0.0.1:3000` | NapCat / LLOneBot 提供 |
| **微信** | `tools/wcferry_http_bridge.py` | `http://127.0.0.1:10089` | 本地 HTTP 脚本，内部调用 `wcferry`（WeChatFerry） |

### QQ（NapCat / LLOneBot）

在 QQ 端启用 OneBot 11 的 **HTTP 服务**（默认 3000）。如果设置了 access token，把它填进设置里的
「Access Token」——应用会以 `Authorization: Bearer <token>` 发送。

用到的接口：

- `get_login_info`、`get_group_list`、`get_friend_list`
- `get_group_msg_history` / `get_friend_msg_history`
- `send_group_forward_msg` / `send_private_forward_msg` ← **合并转发卡片**
- `send_group_msg` / `send_private_msg` ← 降级路径

### 微信（wcferry + 本地 HTTP 桥接）

```powershell
pip install wcferry
python tools\wcferry_http_bridge.py                 # 127.0.0.1:10089
python tools\wcferry_http_bridge.py --port 10099 --debug
```

脚本是**纯标准库**（除 `wcferry` 外无第三方依赖），`wcferry` 缺失时依然能启动并给出明确状态。
设置窗口里点「测试」可以分别验证 QQ 和微信桥接是否连通。

> 默认端口选 10089，而不是 10086（wcferry 守护进程占用）或 10087（本机常被其它程序占用）。
> 端口冲突时用 `--port` 改，并同步改设置里的地址。

---

## 内置框架（NapCat + wcferry）

**应用本体已经包含这两个框架**，放在可执行文件旁边的 `runtime/` 目录里，程序启动时会自动拉起它们。

```
ChatFerry.exe
runtime/
├─ napcat/        NapCat.Shell（注入 QQNT）
├─ wcferry/       wcferry 包（wcf.exe + sdk.dll + spy.dll + Python 客户端）
├─ bridge/        wcferry_http_bridge.py（本仓库的本地 HTTP 桥接）
└─ manifest.json  来源 / 版本清单
```

启动顺序由应用自己编排：

1. **wcferry** — 运行 `wcf.exe start <端口>`（默认 10090）。它会注入微信并把 RPC 交给微信进程后**退出**，
   所以「是否启动成功」以 **端口是否真的在监听** 判定，而不是看进程在不在。
2. **HTTP 桥接** — 用 Python 启动 `wcferry_http_bridge.py --port 10089 --wcf-port 10090`，常驻进程。
3. **NapCat** — 从注册表找到 QQNT 的 `QQ.exe`，写好 `loadNapCat.js`，设置 NapCat 需要的五个环境变量，
   再运行 `NapCatWinBootMain.exe "<QQ.exe>" "NapCatWinBootHook.dll"`（可选 `-q <QQ号>` 快速登录）。

「设置 → 内置框架」里能看到三个组件各自的实时状态（运行中 / 未启动 / 启动失败 + 原因），
并可单独点「启动全部 / 停止 / 刷新状态」。启动失败原因同时会通过托盘气泡提示。

### 框架从哪来

| 组件 | 来源 | 说明 |
|---|---|---|
| **wcferry** | 官方 PyPI wheel（`wcferry 39.6.0.0`，MIT） | 脚本自动下载，只取出运行所需文件 |
| **NapCat** | **你本地 `E:\NapCat.Shell`** | NapCat 上游仓库 `NapNeko/NapCatQQ` 已被删空（README 只剩「到这里告一段落」），因此**不从任何第三方镜像获取**，改用你本机已有的这份 |
| **bridge** | 本仓库 | 即 `tools/wcferry_http_bridge.py` |

`runtime/` 里的二进制**不进 git 仓库**（体积大、且是第三方产物），只被打进 Release 的发布包。
需要重建时：

```powershell
python tools\fetch_runtimes.py --napcat-source E:\NapCat.Shell
```

脚本会自动裁掉 NapCat 里 68.7 MB 的 Linux/macOS 原生插件（Windows 上永远加载不到），
`runtime/` 从 90.6 MB 压到 25.0 MB。

### 前置条件（应用无法替你完成）

1. **微信必须是 3.9.12.51** —— wcferry 只兼容这个版本，且需**已登录**。官方安装包：
   <https://github.com/lich0821/WeChatFerry/releases/download/v39.5.2/WeChatSetup-3.9.12.51.exe>
   （**未**打进发布包，避免包体到 400 MB+）。
2. **QQNT 必须已安装** —— NapCat 是注入 QQNT 运行，不是独立进程。应用会从注册表自动找 `QQ.exe`，
   找不到时在设置里手动填。**NapCat 注入 QQNT 通常需要管理员权限**，非管理员时会明确提示。
   NapCat 起来之后，还需要在 **NapCat WebUI 里新增一个 OneBot 11 HTTP 服务器**（`127.0.0.1:3000`），
   QQ 侧才真正可用 —— 否则 NapCat 本身在跑，但 OneBot 端口不监听，状态里会如实这么写。
   随包**不带任何 NapCat 配置**：`config/` 里的文件名带账号、且 `webui.json` 含 WebUI token，
   属于个人凭据，不应随包分发，NapCat 首次运行会自己生成。
3. **桥接需要本机 Python 3.9+**（`python` 或 `py` 在 PATH 中）以及
   `pip install protobuf pynng requests`（wcferry Python 客户端的依赖，未随包提供）。

### 端口占用（重要）

`wcf.exe` 会同时占用 `RPC 端口` **和** `RPC 端口 + 1`（后者用于消息流）。默认 10090/10091，
刻意避开 10086/10087 —— 因为本机 **10087 被其它程序占用**，用默认值会导致消息流绑不上。
检测到 `端口+1` 冲突时，状态里会直接写明冲突端口。

---

## 开机自启

设置窗口 → 「启动」分区：

- ☑ **开机自动启动 ChatFerry**
- ☑ 启动后最小化到通知区域（不显示窗口）
- ☑ 关闭窗口时最小化到通知区域，而不是退出

实现方式：写入**当前用户**的启动项

```
HKCU\Software\Microsoft\Windows\CurrentVersion\Run    值名：ChatFerry
```

- 不需要管理员权限（`app.manifest` 声明 `asInvoker`）。
- 设置窗口会**原样显示**将要写入的命令行，例如：
  `"C:\path\ChatFerry.exe" --minimized`
- 如果是用 `dotnet ChatFerry.dll` 方式运行，则登记 `"dotnet.exe" "…\ChatFerry.dll" --minimized`。
- 取消勾选会删除该值。**关闭自启不需要卸载程序，只需要取消勾选。**
- 写入后会**回读校验**，注册表被策略限制时不会假报成功——对话框会保持打开并报错。

其它启动行为：

- 单实例：重复启动会提示已在运行（命名互斥体 `Local\ChatFerry.SingleInstance`）。
- 托盘图标：双击打开窗口；右键可打开 / 退出。
- 数据目录：`%CHATFERRY_DATA_DIR%` → 否则 `%APPDATA%\ChatFerry`（设置文件为 `settings.json`）。

---

## 转换与"继承昵称和头像"

### 两种合并转发格式

- **微信**：`<appmsg>` 里 `<type>19</type>`，条目列表在 `<recorditem>` 的 CDATA 内嵌 `<recordinfo>` 文档
  （`<datalist><dataitem datatype="1" sourcetime="…"><desc>…</desc></dataitem>`）。
- **QQ**：OneBot 11 的 `node` 数组，
  `[{"type":"node","data":{"name":…,"uin":…,"content":[{"type":"text","data":{"text":…}}]}}]`。

两者都实现**双向**读写（`src/ChatFerry.Core/WeChat` 与 `src/ChatFerry.Core/QQ`），可互相转换。

### 身份继承怎么落地

转发时有两种模式（右侧面板的勾选框 / 设置里的默认值）：

| 模式 | 效果 |
|---|---|
| **继承当前软件**（默认） | 每条消息改写成目标应用当前登录账号：微信侧 `<fromusername>` 是我的 `wxid`，QQ 侧每个 node 的 `uin`/`name` 是我的 QQ 号和昵称 → **显示我自己的昵称和头像** |
| 保留原发送人 | 保留来源里的昵称；微信 `wxid_*` 在 QQ 没有对应号码，会映射为一个**确定性的 10 位合成 uin**（昵称正常显示，但 QQ 拿不到头像） |

QQ 头像由 uin 决定（`https://q1.qlogo.cn/g?b=qq&nk=<uin>&s=640`），微信头像由 `fromusername`
决定——所以"继承我自己的账号"天然就等于继承了头像。

列表里的头像用的是**首字母色块**，不去下载远端图片：客户端给的头像 URL 可能不可达，而界面绝不能
因为一个阻塞的网络请求而卡住。真正参与转发的是载荷里的 id / URL，不是窗口里的图片。

---

## 能力与限制（如实说明）

| 能力 | 状态 |
|---|---|
| 读取 QQ 会话与最近消息 | ✅ 走 OneBot 历史接口 |
| 向 QQ 发送合并转发卡片 | ✅ `send_*_forward_msg`；被拒绝时自动降级为文本并在状态栏说明 |
| 读取微信会话 | ✅ 好友 + 群聊 |
| 读取微信**历史**消息 | ⚠️ wcferry 只通过接收回调投递消息，脚本缓存**启动之后**收到的消息（每会话环形缓冲 1000 条），不读数据库历史 |
| 向微信发送合并转发**卡片** | ⚠️ 取决于 wcferry 版本是否暴露 appmsg 发送接口；有则发真实 type 19 卡片，否则改发格式化文本，并把 `strategy` 如实回报给界面 |
| 图片 / 语音 / 视频 / 文件 | ⚠️ 变成占位文本（`[图片]`、`[语音]`、`[视频]`、`[文件] 名`）。**合并转发本身就是引用列表，不携带媒体本体**，源媒体的 CDN 地址与 aes key 无法凭空构造——这是格式的固有限制，不是实现缺陷 |
| 改微信/QQ 原生多选转发菜单 | ❌ 不做（未注入客户端 DLL）。跨应用转发在应用自己的窗口里完成 |

真实世界兼容性处理：

- 微信真实载荷把内嵌 `<recordinfo>` 放在 `<recorditem>` 的 CDATA 里，而内层文档自己又含 CDATA，
  内层的 `]]>` 会提前闭合外层——**整个文档因此不是合法 XML**。解析器先走严格 DOM，
  失败后退化为「文本定位 `<recorditem>` → 去掉 CDATA 标记 → 解析内层 XML」。
- `<recorditem>` 被拆成多个 CDATA 片段时，所有文本节点会被拼接。
- 只有 `<content>` 文本块的老式载荷也能解析（按「发言人:」行切分）。
- JSON 用**宽松转义**（不把中文写成 `\uXXXX`），既减小体积也避免部分 OneBot 实现解析转义出错。
- 所有桥接调用**不抛异常**，失败以 `SendResult` / `LastError` 返回，界面不会因为一次网络错误崩掉。

---

## 项目结构

```
ChatFerry/
├─ ChatFerry.sln
├─ build.ps1                      构建 / 测试 / 发布脚本
├─ src/
│  ├─ ChatFerry.Core/             领域模型、格式转换、框架编排（无 UI、无网络）
│  │  ├─ Models/                  ChatMessage, PackedRecord, ForwardOptions…
│  │  ├─ WeChat/                  WeChatMergeForwardXml（type 19 读写）
│  │  ├─ QQ/                      QQForwardNodes, OneBotSegments
│  │  ├─ Packing/                 RecordPacker, RecordSummary
│  │  ├─ Conversion/              RecordConverter（跨应用 + 身份继承）
│  │  ├─ Runtime/                 RuntimeSupervisor, NapCatLaunchPlan, QqInstallLocator
│  │  ├─ Settings/                AppSettings, SettingsStore
│  │  ├─ Autostart/               AutoStartManager（注册表 Run 值）
│  │  └─ Serialization/           JsonDefaults
│  ├─ ChatFerry.Bridges/          IClientBridge + 三个实现
│  │  ├─ OneBot11Bridge.cs        QQ（NapCat / LLOneBot）
│  │  ├─ WeChatHttpBridge.cs      微信（Python 桥接脚本）
│  │  ├─ MockBridge.cs            离线模拟，便于不装客户端也能试界面
│  │  └─ BridgeFactory.cs
│  └─ ChatFerry.App/              WPF 界面
│     ├─ MainWindow.xaml          三栏主窗口
│     ├─ SettingsWindow.xaml      设置（开机自启 / 内置框架 / 桥接）
│     ├─ ViewModels/              MainViewModel, SettingsViewModel, RuntimeRowVm…
│     ├─ Services/TrayService.cs  托盘图标
│     └─ Infrastructure/          ObservableObject, RelayCommand, Avatar
├─ tests/ChatFerry.Tests/         手写微型测试框架（52 项，无 NuGet）
├─ tools/
│  ├─ wcferry_http_bridge.py      微信本地 HTTP 桥接（纯标准库）
│  └─ fetch_runtimes.py           组装 runtime/（下载 wcferry + 拷贝 NapCat）
└─ runtime/                       内置框架（不进 git，随 Release 发布）
   ├─ napcat/  wcferry/  bridge/  manifest.json
```

分层原则：`Core` 不引用 `Bridges`，`Bridges` 不引用 `App`；界面是薄壳，行为都在 ViewModel 里。

---

## 构建与测试

```powershell
./build.ps1              # 编译整个解决方案
./build.ps1 -Test        # 编译并跑测试
./build.ps1 -Release -Test -Publish   # 发布自包含单文件到 artifacts/publish
```

或直接用 dotnet：

```powershell
dotnet build ChatFerry.sln -m:1
tests\ChatFerry.Tests\bin\Debug\net10.0-windows\ChatFerry.Tests.exe
```

> `-m:1`（单节点）不是凑巧：并行还原在这台机器上会稳定地让
> `_GenerateRestoreProjectPathWalk` 失败且不报任何错误，单节点则完全正常。`build.ps1`
> 因此固定传 `-m:1`。

测试覆盖（52 项，全部零外部依赖）：

- 微信 XML / QQ node 的双向读写、CDATA 终止符、真实畸形载荷、旧式 `<content>` 回退
- 跨应用转换（微信 → QQ、QQ → 微信）与身份继承 / 保留
- 打包排序与标题、摘要长度上限
- 两个桥接对桩 HTTP 的全部行为：探测、会话排序、历史、合并转发、**降级路径**、token 头、不可达
- 模拟桥接端到端
- 设置读写（含缺失 / 损坏文件）、`Normalize` 钳制
- 开机自启的命令行拼装与**真实注册表往返**（测试结束会恢复原有状态）
- 内置框架：`runtime/` 路径解析、NapCat 启动方案（环境变量 / 参数 / 加载脚本 / 无 BOM）、
  监管器状态机、真实 TCP 端口探测

另有两组**可选**的实机检查：

```powershell
# 需要桥接脚本正在运行，验证 .NET 与 Python 两侧对 HTTP 契约理解一致
tests\ChatFerry.Tests\bin\Debug\net10.0-windows\ChatFerry.Tests.exe --live

# 真的拉起内置框架（桥接 + wcferry），验证能起来并真的监听端口
tests\ChatFerry.Tests\bin\Debug\net10.0-windows\ChatFerry.Tests.exe --runtime
```

`--runtime` 里**不会启动 QQNT**：测试不应当在开发机上弹出一个 QQ。NapCat 只走纯规划路径的断言。

---

## 设置项一览

| 分组 | 设置 | 默认 |
|---|---|---|
| 启动 | 开机自动启动 | 关 |
| 启动 | 启动后最小化到通知区域 | 开 |
| 启动 | 关闭窗口时最小化到通知区域 | 开 |
| 内置框架 | 程序启动时自动启动内置框架 | 开 |
| 内置框架 | 启动微信侧（wcferry + 桥接） | 开 |
| 内置框架 | 启动 NapCat（QQ） | 开 |
| 内置框架 | wcferry RPC 端口（另占 端口+1） | 10090 |
| 内置框架 | QQ.exe 路径 / 快速登录 QQ 号 / Python 路径 | 空（自动检测） |
| 桥接 | 使用模拟桥接（离线演示） | 关 |
| 桥接 | QQ OneBot 地址 / Access Token | `http://127.0.0.1:3000` / 空 |
| 桥接 | 微信桥接地址 | `http://127.0.0.1:10089` |
| 转发 | 默认继承当前软件的昵称和头像 | 开 |
| 转发 | 发送前弹出确认 | 开 |
| 转发 | 合并转发标题（留空自动） | 空 |
| 转发 | 每次读取消息条数（10–2000） | 200 |
| 转发 | 默认目标应用 | QQ |

想不装任何客户端先看界面效果：勾上「使用模拟桥接」，两个应用都会用内置假数据，
发送会走完整的转换流程但不会真的发出（状态栏会写明「模拟发送」）。
