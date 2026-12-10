# CouchPilot

Control your PC from a phone on the same network.

## On the PC

Download [CouchPilot.exe](https://github.com/caioavidal/CouchPilot/releases/latest/download/CouchPilot.exe) and run:

```
CouchPilot.exe install
```

Approve the administrator prompt. Stay signed in to Windows. The install message prints two addresses and a pairing code. Enter the code in the app. Run `CouchPilot.exe code` to see the code again. The phone has to be on the same network.

## Android

1. Open the `http://…:8780` address in Chrome.
2. Download the certificate and install it as a CA certificate. If the file does not open, use Settings → Security → Install a certificate → CA certificate.
3. Close Chrome and open it again.
4. Open the `https://…:8777` address. In the Chrome menu, choose Install app.

## iPhone

1. Open the `http://…:8780` address in Safari and download the certificate.
2. Go to Settings → General → VPN & Device Management and install the CouchPilot profile.
3. Go to Settings → General → About → Certificate Trust Settings and enable CouchPilot.
4. Open the `https://…:8777` address in Safari, then Share → Add to Home Screen.

## Use

The first screen asks for the pairing code from the PC. The home screen shows **Current process:** and the app in front.

- **Esc, Enter, Alt Tab, Alt F4, Win D, Ctrl G**, and F1–F12 send that key.
- **Keyboard** types. **Mouse** moves the pointer. Tap the pad, or use Left and Right, to click.
- **Processes** lists the windows you can see. **Open** brings one forward. **Close** asks it to quit. **Force close** ends it after a second tap.
- **Sleep** sleeps the PC after a second tap.

![CouchPilot](screenshot.png)
