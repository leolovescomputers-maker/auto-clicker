# Auto Clicker

A tiny, free auto clicker for Windows. Nothing to install.

![Auto Clicker window](screenshot.png)

## Features

- Set the time between clicks, from 1 ms up to 1 hour
- Left, right or middle button, single or double click
- Start and stop from anywhere with a hotkey (F6 to F10)
- Stop automatically after a set number of clicks
- Click wherever the mouse is, or always at a fixed spot
- Never clicks its own window, so you can always reach Stop

## How to use

1. Download `AutoClicker.exe` from this repository's Releases page and open it.
2. Set how often to click.
3. Point at the place you want clicked and press **F6**. Press **F6** again to stop.

To use a fixed spot, tick **Fixed spot**, press **Pick**, and point at the place. It saves after 3 seconds.

## Good to know

- **Windows may show "Windows protected your PC".** The app is not code-signed. If you trust it, choose **More info**, then **Run anyway**. You can also read the code and build it yourself.
- **Nothing happens in a program that runs as administrator?** Run Auto Clicker as administrator too.
- **Check the rules first.** Some online games ban auto clickers.

## Build it yourself

Double-click `build.bat`. It uses the C# compiler that comes with .NET Framework 4 on 64-bit Windows, so there is nothing else to download. All the code is in `AutoClicker.cs`.

## License

[MIT](LICENSE)