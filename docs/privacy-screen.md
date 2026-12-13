# Privacy Screen (Windows Host)

[English](privacy-screen.md) · [简体中文](privacy-screen.zh-CN.md)

OpenUU's Privacy Screen mirrors the feature of the same name in NetEase UU Remote: anyone
standing in front of the controlled computer sees nothing but a lock skin, while the remote
controller keeps streaming the **real desktop**.

- **Since**: v0.12.0
- **Supported platform**: Windows host (the controlled machine). macOS and Linux hosts are not
  supported yet.
- **Minimum OS**: Windows 10 2004 (build 19041) or newer. Older systems cannot use
  `WDA_EXCLUDEFROMCAPTURE`, and the controller shows "Privacy Screen Is Not Supported on the
  Host OS".

---

## 1. What problem it solves

When you work remotely from an office, a café or a shared desk, the most awkward moment is not
a stuttering stream — it is standing up for a coffee and discovering that the person behind you
is reading your desktop, your chat window, or your password manager.

The Privacy Screen hands that decision to the person sitting at the machine:

| Viewer | What they see while the Privacy Screen is on |
| --- | --- |
| The person in front of the machine | The lock skin (brand glyph, headline, message, unlock hint) — no desktop content at all |
| The remote controller | The **real desktop**, with no change to image quality or responsiveness |

It also covers the "I am not at this computer, but someone is standing next to me" case: local
keyboard and mouse input is swallowed, so the bystander can neither read the screen nor type
into your windows.

---

## 2. Quick start

### 2.1 The host grants consent first

Privacy Screen permission is on by default, but the person at the host machine always has the
final say:

1. On the controlled machine, open OpenUU → **Settings**
2. Find the **Privacy Screen** switch. Keep it checked = the controller may mask this machine.
3. Uncheck it = the controller can no longer enable the Privacy Screen (its button goes grey and
   reads "Privacy Screen Is Disabled on the Host").

> The switch can be flipped at any time. Unchecking it immediately releases an active mask.

### 2.2 The controller turns it on

In the remote-session window (Proxy Window), click the **🛡 Privacy Screen** button on the
toolbar, or right-click it to open the context menu:

- **Turn On Privacy Screen / Turn Off Privacy Screen** — the main switch.
- **Allow Local Ctrl+Alt+Shift+P to Unmask Temporarily** — whether the local user at the host
  may lift the mask themselves.
- **Lock Windows Session After Unmask** — lock the Windows session immediately after a local
  unmask.
- **Choose Privacy Screen Cover Image** — attach your own cover (PNG/JPEG, **up to 8 MB**).
- **Restore Default Privacy Screen Cover** — drop the custom cover again.
- **Edit Privacy Screen Text** — customise the mask headline and message.

The button mirrors the live host state:

| Button state | Meaning |
| --- | --- |
| Hidden | The host OS cannot mask screens |
| Greyed out | The host revoked consent (Privacy Screen disabled in host settings) |
| Highlighted (active) | The Privacy Screen is in effect |
| Active with a warning colour | Capture exclusion failed — a remote screenshot **may still** read the screen |

---

## 3. What the local user can do

While the Privacy Screen is on, the person sitting at the host machine can press
**Ctrl + Alt + Shift + P** to unmask temporarily — handy for a quick look at the screen or for
taking over the session.

- If the controller turned off "Allow Local Unmask Temporarily", the key does nothing and the
  mask shows "Local unmask is disabled by the host — ask the controller to release it".
- With "Lock Windows Session After Unmask" enabled, the unmask is followed immediately by a
  Windows session lock, so local work requires signing in again.

---

## 4. Automatic release rules

The Privacy Screen never leaves a machine masked unattended. The mask is released
automatically, and the controller is told why:

| Trigger | Status shown on the controller |
| --- | --- |
| The control link drops | "Control Link Dropped · Privacy Screen Auto-Released" |
| The host turns the Privacy Screen switch off | "Privacy Screen Is Disabled on the Host" |
| The host leaves host mode / the service stops | The overlay is destroyed |
| A local key press unmasked it | "Unmasked by Local Key Press · Privacy Screen Disabled" |

---

## 5. Implementation notes

### 5.1 Capture exclusion (the critical part)

Each overlay window is flagged `WDA_EXCLUDEFROMCAPTURE` right after it is created:

```csharp
Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
```

The host's capture pipeline (DXGI Desktop Duplication and `PrintWindow`) therefore keeps
grabbing the **real desktop**, while the physical monitor shows only the mask. The
implementation then reads the affinity back with `GetWindowDisplayAffinity` to verify it; if the
exclusion did not take effect, the state is flagged `capture_leak` and the controller warns
that "Screen Capture May Still Leak — disable the Privacy Screen". **In that situation, turn the
Privacy Screen off — do not rely on it for confidentiality.**

### 5.2 Input shield

Low-level keyboard and mouse hooks (`WH_KEYBOARD_LL` / `WH_MOUSE_LL`) swallow **hardware**
input but pass **injected** input straight through:

```csharp
// Remote injection is allowed through (SendInput sets the INJECTED flag).
if ((kbd.flags & Native.LLKHF_INJECTED) != 0) return Native.CallNextHookEx(...);
```

Remote control therefore stays fully functional while the local user is locked out.

### 5.3 Multiple monitors and layout changes

The mask covers **every physical monitor** of the host, is re-asserted to the top of the
z-order by a timer, and is rebuilt when the display layout changes (a monitor is plugged in,
the resolution changes) — so newly attached screens are masked as well.

### 5.4 Custom cover art and copy

- **Cover image**: PNG/JPEG, capped at **8 MiB** (the protocol layer enforces the same limit in
  `openuu_send_privacy_screen_req`). The image travels as Base64 inside `privacy_screen_req`,
  is validated on the host, applied to every monitor, and reported back with its **SHA-256
  hash** plus whether the artwork is really in use.
- **Copy**: leaving the headline or message blank uses the default wording. Saving re-applies the
  mask on the host screen immediately.

### 5.5 Protocol and FFI

| Layer | Contents |
| --- | --- |
| Protobuf | `PrivacyScreenRequest` (mode `OFF`/`ON`/`TOGGLE`, local-unlock and lock-on-unlock flags, custom title/subtitle, PNG payload), `PrivacyScreenState` (supported / active / allowed_by_host / capture_transparent / monitor_count / status_hint / unlock_hotkey / image_hash) |
| Message types | `privacy_screen_req` = 69, `privacy_screen_state` = 70 |
| Rust FFI | `openuu_send_privacy_screen_req(...)`, `openuu_send_privacy_screen_state(...)` |

---

## 6. Troubleshooting

| Symptom | Cause and fix |
| --- | --- |
| The controller button is missing | The host is older than Windows 10 2004 (build 19041) |
| The button is greyed out with "Privacy Screen Is Disabled on the Host" | The host has not granted consent — enable the Privacy Screen switch in the host's Settings |
| "No maskable display was found on the host" | The host has no usable display, or the display driver misbehaves |
| "Privacy Screen Image Must Be Under 8 MB" | The cover image on the controller is too large — use a smaller one |
| "Host Rejected This Image — try another format or size" | The image could not be decoded (corrupt or exotic codec) — use PNG/JPEG |
| Active, but "Screen Capture May Still Leak" | `SetWindowDisplayAffinity` failed (old Windows, a Remote Desktop session, driver limits) — disable the Privacy Screen |
| Ctrl+Alt+Shift+P does nothing locally | The controller disabled "Allow Local Unmask Temporarily" |

The host log (`%LOCALAPPDATA%\OpenUU\Logs\openuu.log`) records every state change:

```
[PRIVACY] privacy: activated on 1 monitor(s), capture_transparent=True
[PRIVACY] privacy: deactivated (client_disconnected)
```

---

## 7. Where the code lives

- Implementation: `apps/windows/OpenUUApp/Host/PrivacyScreenManager.cs`
- Controller UI: `apps/windows/OpenUUApp/Client/ProxyWindow.xaml.cs`
- Host service wiring: `apps/windows/OpenUUApp/Service/ServiceHostWorker.cs`
- Copy editor dialog: `apps/windows/OpenUUApp/Views/PrivacyScreenTextDialog.cs`
- Protocol definition: `proto/openuu.proto`, `crates/openuu-core/src/ffi.rs`
- Changelog: `CHANGELOG.md` (the v0.12.0 entry, English + Simplified Chinese)
