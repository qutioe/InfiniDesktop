# A guide to the code

InfiniDesktop is C# on .NET Framework 4.8: Direct2D (through Vortice) draws the canvas, WPF the panels.

**About the comments:** many say "Phase 24", "#49", "§6.7" or "docs/phase24-…-decisions.md". Those point to the private
notes InfiniDesktop was developed with, which aren't in this repository. The comments make sense without them.

| Folder | What |
|---|---|
| `src/` | InfiniDesktop itself |
| `agent/` | InfiniDesktop Agent: runs plugins on another computer and shows them here |
| `updater/` | Installs a newer package over this one |
| `plugins/` | The bundled plugins. DualTest and GpuDemo are for measuring and as examples |
| `sdk/` | What plugins are written with ([README](../sdk/README.md)); [the protocol](plugin-protocol.md) |
| `tools/` | PluginHarness tests a plugin without InfiniDesktop; DualProbe and FrameCap measure delay and flicker; StressPlugin misbehaves on purpose |
| `tests/` | xUnit tests |

## Where things are in src

```
src/
  Program.cs              entry point, single-instance
  AppController.cs        wiring, render-on-demand loop, re-hook health check, input routing
  TrayIcon.cs             exit / re-attach menu
  Shell/DesktopLayer.cs   WorkerW/Progman discovery (24H2 + legacy layouts), health diagnosis
  Shell/DesktopHostWindow.cs  layered Win32 container + WPF HwndSource in the desktop layer
  Rendering/D2DImageSurface.cs  D2D → shared D3D11 texture → D3D9Ex → D3DImage
  Rendering/CanvasRenderer.cs   culled drawing of grid + placeholder icons
  Canvas/CanvasScene.cs   canvas items, spatial grid (mutable, lock-protected), placeholder demo scene
  Folder/FolderCanvasSource.cs  folder → scene sync: enumerate, watch, reconcile, auto-place, save
  Folder/FolderLayoutStore.cs   per-folder .infinidesktop.json
  Shell/ShellIconLoader.cs      real shell icons + display names on a background STA thread
  Input/CanvasInteraction.cs    select / drag items / rubber band / double-click / pan
  Input/InputBindings.cs        design doc GetActionForInput table (defaults only)
  Input/MagneticSnap.cs         magnetic snap state machine (grid zones)
  Canvas/Zone.cs, ZoneSet.cs    zones: hard-stop geometry, membership, hover/fade, hit testing
  Canvas/KineticCamera.cs drag + exponential-decay momentum, edge clamping
  Input/DesktopMouseHook.cs     WH_MOUSE_LL on its own thread
  Input/DesktopIconHitTester.cs cross-process LVM_HITTEST against Explorer's icon view
  Shell/ShellContextMenu.cs     real shell context menus (items + folder background), shell rename
  Shell/RenameBox.cs            in-place rename editor
  Shell/ExplorerDesktopIcons.cs hide/show Explorer's icon window while the app runs
  Navigation/NavigationModel.cs, DesktopTransition.cs  hierarchy, siblings, breadcrumb; transition curves
  Navigation/BackgroundPreview.cs  next-desktop preview: parallax camera, cached blurred region
  Portals/Portal.cs, AppController.Portals.cs  portals
  AppController.Preview.cs      preview lifecycle and adoption, display modes, fisheye input rules
  AppSettings.cs                app-wide display settings (settings.json)
  Rendering/Fisheye.cs          per-axis focus+context mapping
  Rendering/EdgeRadar.cs, IconColors.cs  edge dots; amalgam icon colors
sdk/InfiniDesktop.PluginSdk/  plugin protocol, pipe transport, PluginBase for plugin authors
  Plugins/PluginHost.cs, PluginProcess.cs, PluginManifest.cs, PluginTrust.cs, PluginChrome.cs  host side
  AppController.Plugins.cs      instances on desktops: load/save, input, pinning, drag-and-drop
  Rendering/CanvasRenderer.Plugins.cs  display lists, stand-ins, the hover frame
  Surface/ControlSurfaceWindow.cs  control surface: toolbars, breadcrumb, tabs, placement (floating / AppBar / full monitor)
  Surface/MinimapView.cs, Minimap.cs, OverviewPanel.cs, SettingsPanel.cs  map, stack/tree, settings
  Surface/Monitors.cs, GlobalHotkey.cs, SurfaceTheme.cs, SurfaceWidgets.cs  monitors + AppBar, hotkey, touch-first styles
  AppController.Surface.cs      the surface's host: state, commands, bookmarks and toolbar buttons per desktop, corner map
  Rendering/CanvasRenderer.CornerMap.cs  the corner minimap
  Input/TouchGestures.cs, RawTouchInput.cs, AppController.Touch.cs  canvas touch
  Virtual/VirtualDesktops.cs, Rules.cs, VirtualCanvasSource.cs  virtual desktops: store, rules, new-files bins, file identity
  AppController.Virtual.cs, AppController.Rules.cs  their commands and menus; zone rules; Surface/RuleEditorWindow.cs
```
