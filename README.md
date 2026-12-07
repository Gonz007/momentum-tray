# Momentum Tray

A Windows 11 tray app for the Sennheiser MOMENTUM 4. The panel opens next to the clock and follows Windows light and dark modes and the system accent color. Its footer shows the Bluetooth connection and headset battery level. The app interface is in Spanish.

| Dark mode | Light mode |
| --- | --- |
| ![Dark panel with a teal accent](assets/dark-mode.png) | ![Light panel with a blue accent](assets/light-mode.png) |

## Get started

1. Pair your MOMENTUM 4 headphones in Windows Bluetooth settings.
2. Download and run the portable executable from [Releases](https://github.com/Gonz007/momentum-tray/releases/latest).
3. Click the headphones icon in the system tray to open the panel. If the icon is under the hidden icons arrow, drag it next to the clock.

Closing the panel leaves Momentum Tray in the system tray. To quit, right-click the tray icon and select **Salir de Momentum Tray**. To launch it at sign-in, enable **Iniciar con Windows** in **Ajustes** and keep the executable in the same folder.

## Controls

| Tab | What you can control |
| --- | --- |
| Noise control (**Ambiente**) | Active noise cancellation, transparency, adaptive mode, noise control off, wind noise reduction, and pausing at full transparency. |
| Audio (**Sonido**) | Five-band equalizer, bass boost, neutral sound, and podcast mode. The equalizer requires headset firmware 3.18 or later. |
| Connections (**Conexión**) | View paired devices, connect or disconnect other paired devices, and open Windows Bluetooth settings. |
| Settings (**Ajustes**) | On-head detection, smart pause, touch control lock, call comfort, auto-answer, auto power-off, and launch at sign-in. |

Momentum Tray reads the four tabs in the background when it detects the headphones. It refreshes values over Bluetooth. When you reopen the panel, the noise control mode and percentage appear after a fresh reading so changes made with the headset's touch controls are reflected. Use Sennheiser Smart Control Plus for firmware updates and hearing personalization.

## Build from source

Run `./build.ps1` in PowerShell on Windows 11 x64. Use `-OutputPath` to set a different destination. The build uses .NET Framework and Windows metadata included with Windows.

Momentum Tray controls the headphones over Bluetooth using GAIA v3. See the community [sennheiser-control protocol reference](https://github.com/xndbogdan/sennheiser-control/blob/main/PROTOCOL.md) and [momentum-control](https://github.com/Ariazonaa/momentum-control).
