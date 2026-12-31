# Auto Clicker

A tiny, free auto clicker, key presser and mouse jiggler for Windows. Nothing to install.

![The modern interface](screenshot.png) ![The classic interface](screenshot-classic.png)

## Features

- A computer-themed interface: a little monitor shows your settings as a typed command, in green, amber or blue
- Prefer the old look? Switch to the classic interface at any time
- Click the mouse, or press a keyboard key of your choice
- Jiggle the mouse to stop your PC going idle
- Remembers your settings for next time
- Set the time between clicks or key presses, from 1 ms up to 1 hour
- Left, right or middle button, single or double press
- Start and stop from anywhere with a hotkey (F6 to F10)
- Stop automatically after a set number of clicks or presses
- Click wherever the mouse is, or always at a fixed spot
- Add a random extra wait between presses so the timing is not perfectly even
- Hold a key or mouse button down until you stop it (**Press type: Hold**)
- Press combinations by adding Ctrl, Shift or Alt, such as Ctrl+C or Shift+click
- Start delay: count down before starting, so you have time to switch windows
- Time limit: stop automatically after a set number of minutes
- Dark mode for the classic interface
- Optional beep on start and stop, and a choice of whether the window stays on top
- Never clicks or types into its own window, so you can always reach Stop

## Modern or classic

The app opens in the modern interface. Press **Classic view** at the bottom to use the plain window, and **Switch to modern** to go back. Both have the same settings, and the app remembers which one you used.

In the modern interface, click a number to type it, or use the buttons beside it or the mouse wheel. Click the color name at the bottom to change the screen color.

## How to use

1. Download `AutoClicker.exe` from this repository's Releases page and open it.
2. Set how often to click.
3. Point at the place you want clicked and press **F6**. Press **F6** again to stop.

To use a fixed spot, tick **Fixed spot**, press **Pick**, and point at the place. It saves after 3 seconds.

### Pressing a key instead

1. Choose **Keyboard** at the top.
2. Click the key button, then press the key you want.
3. Click into the window that should get the key and press **F6**. Press **F6** again to stop.

Keys go to whichever window is active, so stop it before switching to something else.

### Mouse jiggler

1. Choose **Jiggler** at the top.
2. Choose roughly how many pixels to move and how many seconds to wait between moves.
3. Press **F6** to start and **F6** again to stop.

The pointer moves slightly and goes straight back. It never clicks in this mode.
Made by Claude code. 

## Good to know

- **Windows may show "Windows protected your PC".** The app is not code-signed. If you trust it, choose **More info**, then **Run anyway**. You can also read the code and build it yourself.
- **Nothing happens in a program that runs as administrator?** Run Auto Clicker as administrator too.
- **Check the rules first.** Some online games ban auto clickers.
- **Where settings are kept.** They are saved when you close the app, in `%APPDATA%\AutoClicker\settings.txt`. Delete that file to go back to the defaults.

## Build it yourself

Double-click `build.bat`. It uses the C# compiler that comes with .NET Framework 4 on 64-bit Windows, so there is nothing else to download. All the code is in `AutoClicker.cs`.

## License

[MIT](LICENSE)
