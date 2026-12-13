# 隐私屏（Windows 被控端）

[English](privacy-screen.md) · [简体中文](privacy-screen.zh-CN.md)

OpenUU 的「隐私屏」对标网易 UU 远程的同名功能：站在被控电脑前的人只能看到一块锁定皮肤，
而远端控制端推流看到的**仍然是真实桌面**。

- **当前版本**：v0.12.0
- **支持平台**：Windows 被控端（主机端）。macOS / Linux 主机暂不支持。
- **最低系统要求**：Windows 10 2004（内部版本 19041）或更新。低于该版本的系统无法使用
  `WDA_EXCLUDEFROMCAPTURE`，控制端会显示「被控端系统版本不支持隐私屏」。

---

## 1. 它解决什么问题

在办公室、咖啡厅或共用工位远程办公时，最尴尬的瞬间不是网络卡顿，而是你站起来倒杯水，
背后的人直接看到了你的桌面、聊天窗口或密码管理器。

隐私屏把这件事交给被控端自己决定：

| 视角 | 隐私屏开启时看到的内容 |
| --- | --- |
| 站在机器前的人 | 遮罩皮肤（品牌图标 + 标题 + 说明 + 解锁提示），看不到任何桌面内容 |
| 远端控制端 | **真实桌面**，画质与操作完全不受影响 |

隐私屏还顺带解决了「我不在这台电脑前，但有人在我旁边」的场景：本机键盘与鼠标输入会被
拦截，旁人既看不到屏幕，也无法用键盘乱操作你的窗口。

---

## 2. 快速上手

### 2.1 被控端（主机）先授权

隐私屏默认开启权限，但被控端用户拥有最终决定权：

1. 在被控端打开 OpenUU → **设置**（Settings）
2. 找到 **隐私屏**（Privacy Screen）开关，保持勾选 = 允许控制端遮罩本机
3. 取消勾选 = 控制端将无法开启隐私屏（控制端按钮会置灰并提示「被控端已关闭隐私屏开关」）

> 这个开关随时可以改。取消勾选会立即解除已经生效的遮罩。

### 2.2 控制端开启隐私屏

在远端会话窗口（Proxy Window）工具栏上点击 **🛡 隐私屏** 按钮，或右键该按钮打开菜单：

- **开启隐私屏 / 关闭隐私屏** —— 主开关
- **允许本机 Ctrl+Alt+Shift+P 临时解除** —— 是否让被控端本地用户能自己解除遮罩
- **解除后锁定 Windows 会话** —— 本地解除后立即调用 `LockWorkStation()` 锁屏
- **更换隐私屏封面图片** —— 自定义封面（PNG/JPEG，**不超过 8 MB**）
- **恢复默认隐私屏封面** —— 撤销自定义封面
- **编辑隐私盘文字** —— 自定义遮罩上的标题与说明

按钮会实时反映被控端状态：

| 按钮表现 | 含义 |
| --- | --- |
| 隐藏 | 被控端系统不支持隐私屏 |
| 置灰 | 被控端已关闭隐私屏开关（未授权） |
| 高亮（激活态） | 隐私屏正在生效 |
| 激活但带警示色 | 采集排除失败，远端截屏**可能仍能**读到屏幕内容 |

---

## 3. 被控端本地用户能做什么

隐私屏开启后，被控端本地用户默认按 **Ctrl + Alt + Shift + P** 即可临时解除遮罩，
方便本人看一眼屏幕或接管操作。

- 如果控制端在菜单里关闭了「允许本机临时解除」，本地按键无效，遮罩上会显示
  「本地解锁已被宿主禁用，请联系控制端解除」。
- 勾选了「解除后锁定 Windows 会话」时，按键解除后会立即锁定 Windows 会话，
  需要重新登录才能继续本地操作。

---

## 4. 自动解除规则

隐私屏**不会**在无人看管时把一台电脑永久遮住。以下情况遮罩会自动解除，并向控制端回报状态：

| 触发条件 | 状态提示（控制端） |
| --- | --- |
| 控制链路断开 | 「控制链路断开，隐私屏已自动解除」 |
| 被控端关闭了隐私屏开关 | 「被控端已关闭隐私屏开关」 |
| 被控端退出主机模式 / 服务停止 | 遮罩销毁 |
| 本地按键解除 | 「已被本机按键解除，隐私屏已自动关闭」 |

---

## 5. 技术实现要点

### 5.1 采集排除（关键）

遮罩窗口在创建后立刻被标记 `WDA_EXCLUDEFROMCAPTURE`：

```csharp
Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
```

被控端的采集管线（DXGI Desktop Duplication 与 `PrintWindow`）因此仍然抓到**真实桌面**，
而物理屏幕上只显示遮罩。实现随后会回读一次 `GetWindowDisplayAffinity` 做校验，
若排除没有真正生效，状态会被标记为 `capture_leak`，控制端会给出「远端截屏可能仍能读取屏幕
内容」的警告——**这种情况请直接关闭隐私屏**，不要依赖它做保密。

### 5.2 输入屏蔽

低级键盘 / 鼠标钩子（`WH_KEYBOARD_LL` / `WH_MOUSE_LL`）吞掉**硬件**输入，
但对**注入**输入直接放行：

```csharp
// 放行远端注入（SendInput 会带上 INJECTED 标志）
if ((kbd.flags & Native.LLKHF_INJECTED) != 0) return Native.CallNextHookEx(...);
```

因此远端控制完全不受影响，本机用户则被彻底挡在门外。

### 5.3 多显示器与布局变化

遮罩会覆盖**被控端全部物理显示器**，并由定时器周期性重新置顶；显示布局变化（插拔显示器、
改分辨率）后会重建遮罩，因此新接入的屏幕也会被覆盖。

### 5.4 自定义封面与文案

- 封面图片：PNG / JPEG，**上限 8 MiB**（协议层 `openuu_send_privacy_screen_req` 同样限制）。
  图片以 Base64 随 `privacy_screen_req` 传输，被控端校验后应用到所有显示器，
  并回报 **SHA-256 图片哈希**以及封面是否真正生效。
- 文案：标题与说明留空时使用默认文案；保存后**立即**重新下发到被控端屏幕。

### 5.5 协议与 FFI

| 层 | 内容 |
| --- | --- |
| Protobuf | `PrivacyScreenRequest`（mode `OFF`/`ON`/`TOGGLE`、本地解锁与解锁后锁屏开关、自定义标题/副标题、PNG 负载）、`PrivacyScreenState`（supported / active / allowed_by_host / capture_transparent / monitor_count / status_hint / unlock_hotkey / image_hash） |
| 消息类型 | `privacy_screen_req` = 69、`privacy_screen_state` = 70 |
| Rust FFI | `openuu_send_privacy_screen_req(...)`、`openuu_send_privacy_screen_state(...)` |

---

## 6. 故障排查

| 现象 | 原因与处理 |
| --- | --- |
| 控制端按钮消失 | 被控端系统低于 Windows 10 2004（build 19041） |
| 按钮置灰，提示「被控端已关闭隐私屏开关」 | 被控端设置里未授权，去被控端打开「隐私屏」开关 |
| 提示「未找到可遮罩的显示器」 | 被控端没有可用显示器，或显示驱动异常 |
| 提示「隐私屏图片不能超过 8 MB」 | 控制端封面图过大，换一张 |
| 提示「被控端未采纳该图片」 | 图片无法解码（损坏或特殊编码），换 PNG/JPEG |
| 激活但提示「远端截屏可能仍能读取屏幕内容」 | `SetWindowDisplayAffinity` 失败（老系统 / 远程桌面会话 / 驱动限制），请关闭隐私屏 |
| 本地按 Ctrl+Alt+Shift+P 无效 | 控制端关闭了「允许本机临时解除」 |

被控端日志（`%LOCALAPPDATA%\OpenUU\Logs\openuu.log`）里可以看到隐私屏的每一次状态变化：

```
[PRIVACY] privacy: activated on 1 monitor(s), capture_transparent=True
[PRIVACY] privacy: deactivated (client_disconnected)
```

---

## 7. 相关资料

- 实现代码：`apps/windows/OpenUUApp/Host/PrivacyScreenManager.cs`
- 控制端 UI：`apps/windows/OpenUUApp/Client/ProxyWindow.xaml.cs`
- 被控端服务接线：`apps/windows/OpenUUApp/Service/ServiceHostWorker.cs`
- 文案编辑对话框：`apps/windows/OpenUUApp/Views/PrivacyScreenTextDialog.cs`
- 协议定义：`proto/openuu.proto`、`crates/openuu-core/src/ffi.rs`
- 更新日志：`CHANGELOG.md`（v0.12.0 条目，中英双语）
