# Architecture

The WPF application stores user preferences per Windows user. MainWindow coordinates display roles, capture source selection, global shortcuts, and the tray. DisplayManager and WindowPlacementStore read and apply native display configuration. DisplayRecovery handles changes in the Windows display topology.

ProjectionManager starts an explicitly selected source and manages the idle background. The native C++ DLL receives capture surfaces from Windows Graphics Capture or DXGI Desktop Duplication and presents to an independent Direct3D 11 swap chain. DXGI capture remains subject to device, display, and capture-border constraints. The native capture DLL and the managed app are built together.

For audio, AudioRouting reads endpoint and session state through Core Audio. It tracks prior per-app assignments so it can restore them. Both mode uses a native WASAPI process-loopback stream restricted to the selected process tree, with a second explicit render endpoint. The implementation uses Windows per-app endpoint policy integration whose behavior may vary by Windows build.

The optional Fireplace player loads libmpv from the application directory or a separately installed mpv.net and plays local media. It opens one player at a time. Video files go in **DualPlay Media** under the user's profile, or **media** beside the portable executable. Use the filenames **fireplace.mp4** and **fireplace-new-year.mp4**.

English and Russian XAML labels are in **Localization/**. Programmatic strings use **Locale**. The language choice is persisted and applied on the next launch.
