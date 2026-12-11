# USBGuard

A lightweight, native Windows USB kill-switch utility inspired by Tails OS. When an enrolled physical USB flash drive is unplugged while armed, USBGuard reacts immediately via kernel Plug-and-Play notifications (`WM_DEVICECHANGE`).

## Features

- **Exact Physical USB Matching (`VID` + `PID` + `SerialNumber`)**: Locks onto the specific hardware serial number of each enrolled USB drive (including USB 3.x UASP and composite USB drives), ignoring keyboards, mice, phones, and even other flash drives of the same model.
- **Multi-Device Support**: Add or remove additional physical USB keys at any time through the built-in **Manage Registered USB Keys** window.
- **Dry-Run Mode Enabled by Default**: Safely tests everything first. When an armed USB key is pulled out in Dry-Run mode, USBGuard runs a brief (~350ms) safe screen-flood preview (if enabled), a small safe diagnostic RAM-scrub check (if enabled), and shows an immediate alert popup, tray notification, and log entry (`usbguard.log`) without shutting down Windows.
- **Flood Screen on Trigger (Anti-Forensics)**: Immediately covers every connected monitor (multi-monitor & HiDPI aware) with topmost borderless overlays, painting a pass of random visual noise followed by solid black (`#000000`) and flushing DWM (`DwmFlush`) to overwrite visible screen content right before shutdown.
- **Scrub Free RAM on Trigger (Best-Effort)**: Allocates bounded chunks of available physical RAM within a tight time budget, zeroes/overwrites every page in memory, and releases them before shutdown — while intentionally preserving generous RAM headroom so Windows does not swap active applications to `pagefile.sys`.
- **Fast Forced Shutdown Mode**: When Dry-Run Mode is disabled, uses Win32 `ExitWindowsEx(EWX_POWEROFF | EWX_FORCE)` (with `InitiateSystemShutdownEx` and `shutdown.exe /s /f /t 0` fallbacks) to close all apps immediately with zero countdown while allowing NTFS to unmount cleanly.
- **Sleep / Hibernate & Explorer Resilience**:
  - Handles `WM_POWERBROADCAST` suspend/resume events with a brief post-resume grace window so USB bus resets during sleep/wake do not cause false shutdowns (while still triggering if an armed key was removed while asleep).
  - Automatically restores the system tray icon (`TaskbarCreated`) if Windows Explorer (`explorer.exe`) restarts, and stays armed across Windows lock/unlock (`Win+L`).
- **Arm-Only-When-Present Protection**: Waits safely (`Waiting for Registered USB`) if booted without your USB inserted, arming automatically as soon as you plug in a registered key.
- **Start with Windows**: Built-in system tray toggle (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).
- **Clipboard Wipe Option**: Uses fast single-shot Win32 clipboard clearing right before shutdown.

## Quick Start

1. Download and run **`USBGuard.exe`** (standalone portable `.exe`, no installer or Administrator rights required — it lives in your system tray).
2. Plug in the USB flash drive you want to use as your kill-switch key.
3. In **Manage Registered USB Keys**, select your USB drive, set a label if desired, and click **Add Selected USB Key**.
4. The tray icon turns **Green (Armed)** while `[DRY-RUN]` is active.
5. **Test it safely:** Unplug your registered USB drive — you will see the brief screen-flood preview (if enabled) followed by the **KILL SWITCH TRIGGERED (DRY-RUN MODE)** alert summarizing screen flood and RAM scrub results without shutting down your PC.
6. Right-click the tray icon to:
   - Toggle **Flood Screen on Trigger (Anti-Forensics)**
   - Toggle **Scrub Free RAM on Trigger (Best-Effort)**
   - Toggle **Clear Clipboard on Trigger**
   - Toggle **Start with Windows**
   - Temporarily **Disarm** (`Monitoring Enabled`) when removing a key intentionally
   - Disable **Dry-Run Mode** (after a confirmation prompt) when you are ready for real instant shutdowns.

## Tray Icon Status Colors

- **Gray**: Disarmed or no USB keys registered yet
- **Amber**: Waiting for a registered USB key to be plugged in (or settling after wake from sleep)
- **Green**: **Armed** (pulling a registered key triggers immediately)
- **Red**: **Triggered** in Dry-Run mode

## Windows Anti-Forensics Limitations & Hardening

USBGuard is designed to react as fast and cleanly as possible on standard Windows, but it is important to understand the real-world differences between a user-mode Windows app and **Tails OS**:

- **Why user-mode Windows cannot wipe all RAM like Tails OS**: Tails OS boots from live read-only media and runs a privileged kernel-level shutdown hook (`kexec`/initramfs) that overwrites nearly all physical RAM *after* every user process has already exited. On Windows, strict virtual memory isolation prevents any user-mode process from reading or overwriting kernel memory, GPU VRAM of other contexts, or pages still owned by other running processes. Furthermore, trying to allocate 100% of physical RAM from user mode would actually *worsen* security by forcing Windows to page sensitive application memory out to `pagefile.sys` on disk. USBGuard therefore performs a **best-effort free-RAM scrub** that keeps generous physical memory headroom untouched to avoid pagefile thrashing while staying fast.
- **Clipboard History (`Win+V`) & Cloud Sync**: Clearing the standard Win32 clipboard removes the current clipboard item, but Windows Clipboard History and Cloud Clipboard Sync can retain earlier copied items. Disable both under **Settings -> System -> Clipboard**.
- **Recommended System Hardening**:
  1. **Enable Full-Disk Encryption (BitLocker or VeraCrypt)**: Essential so files, temp data, and swap remain encrypted at rest once power is cut.
  2. **Disable Hibernation & Fast Startup (`hiberfil.sys`)**: Run in an Administrator terminal:
     ```powershell
     powercfg /h off
     ```
     This deletes `C:\hiberfil.sys` so Windows cannot persist RAM snapshots or kernel session state to disk.
  3. **Clear Virtual Memory Pagefile at Shutdown**: Enable `ClearPageFileAtShutdown` in Local Security Policy (`secpol.msc` -> *Local Policies -> Security Options -> Shutdown: Clear virtual memory pagefile*) or set:
     ```powershell
     reg add "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management" /v ClearPageFileAtShutdown /t REG_DWORD /d 1 /f
     ```
     *(Note: this adds time to normal shutdowns and complements full-disk encryption.)*
  4. **Disable Windows Clipboard History & Sync**: Turn off Clipboard History (`Win+V`) and Cross-Device Sync in Windows Settings.

## Rebuilding & CLI Utilities

To recompile from source using the built-in .NET Framework C# compiler (exit the running USBGuard tray app first so `USBGuard.exe` is not locked):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

To compile to a custom output path (for testing while `USBGuard.exe` is running):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -OutPath .\USBGuard_test.exe
```

Command-line options:
- `USBGuard.exe --dry-run`: Force Dry-Run mode on launch
- `USBGuard.exe --list-usb`: List detected USB devices and their hardware IDs
- `USBGuard.exe --self-test`: Run automated self-tests (safe, no shutdown or long screen lock)
