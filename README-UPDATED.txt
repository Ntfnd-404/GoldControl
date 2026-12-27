GoldControl source update
========================

This package contains the updated WPF project source and the original assets.
The existing Sony HID monitoring, NAudio audio routing, settings, dashboard,
and diagnostic log code have been retained.

Changes in this update
----------------------
- Added ControlCenterWindow.cs, a compact borderless tray flyout.
- Added Control Center and Open GoldControl tray menu commands.
- Left-clicking the tray icon opens the Control Center; its Open GoldControl
  button restores and foregrounds the main window.
- The tray icon is generated dynamically and displays the last known battery
  percentage as digits. Its colour changes for low, medium, and higher charge.
- Uses Assets/Soni.ico as the executable and main-window icon.
- Keeps Assets/GoldHeadset.png unchanged; the yellow Sony graphic in the main
  Connected card is not modified.
- Reworked OverlayWindow.cs into a compact Sony Gold Headset notification with
  vector-drawn headset, microphone, speaker, and battery icons.
- Microphone-muted notifications show the last known battery percentage and
  no longer show the long explanatory sentence. Unmuted notifications have no
  extra detail line.
- Volume notifications include the battery percentage when known.
- Removed button borders/outlines from the main window and Control Center.
- GoldControl now follows Windows Light/Dark mode, accent colour and High
  Contrast settings, updating the main window, Control Center and overlays.
- Added optional persistent custom colours for the window background and
  buttons, using the Windows colour picker. Reset restores Windows colours;
  High Contrast remains controlled by Windows for accessibility.
- Reduced idle overhead conservatively by creating the notification overlay
  only when it is first needed and filtering non-status HID frames before
  dispatching them to the UI thread. No forced garbage collection or slower
  headset polling was introduced.
- Main window and Control Center share one theme-aware playback-device
  dropdown with consistent hover and selection styling.
- Added silent handling for the observed 65-5B wireless-range-loss report:
  the last valid battery, volume, microphone and surround readings are kept,
  no range-loss notification is shown, and audio routing is left untouched.
- Confirmed 6D-5A connection status is displayed as "Connected".
- Windows playback restoration is driven by headset HID state reports only;
  closing GoldControl or losing the USB receiver does not switch the output.
  The selected fallback remains the one used for headset power-off/disconnect.

Build on Windows
----------------
From the GoldControl.App project directory:

  dotnet clean
  dotnet build
  dotnet run

To publish a self-contained single-file Windows build:

  dotnet publish -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true

Important volume-report limitation
----------------------------------
The Sony COL04 monitor is read-only and receives status reports, not a separate
volume-button press event. The notification is shown for every distinct volume
value reported by the receiver. If a button press produces no new report because
the volume value remains unchanged (for example at a limit), the app cannot
reliably identify that press from the currently observed protocol.

Verification
------------
The XAML and project XML were parsed successfully and source consistency was
reviewed. This environment does not have the Windows .NET 10 WPF build toolchain,
so the project has NOT been compiled or run here. Please run the build commands
above on the target Windows machine and share any build output if an adjustment
is needed.
