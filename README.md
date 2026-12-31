# Ferry

Move photos, videos and files between an iPhone and a Windows PC, in both directions.

Ferry uses the USB cable whenever it is plugged in, and Wi-Fi when both are on the same
network. Pull the cable in the middle of a copy and it carries on over Wi-Fi.

**Download:** [Ferry.exe for the PC](https://github.com/Divynag210/iphone/releases/latest/download/Ferry.exe) ·
[Ferry.ipa for the iPhone](https://github.com/Divynag210/iphone/releases/latest/download/Ferry.ipa)

## Install on the PC

Needs Windows 10 or 11, 64-bit.

1. Download `Ferry.exe` and open it. It is a single file, there is nothing to install.
2. Windows may say "Windows protected your PC", because the file carries no paid signature.
   Choose **More info**, then **Run anyway**.
3. For the cable, Windows needs Apple's driver. It comes with iTunes, or with the free
   Apple Devices app from the Microsoft Store.

## Install on the iPhone

Needs iOS 17 or newer. Apple only runs apps from outside the App Store when they are signed
with an Apple ID, and the free tool Sideloadly does that with yours.

1. Download `Ferry.ipa` to the PC.
2. Install [Sideloadly](https://sideloadly.io). It needs iTunes and iCloud from Apple's
   website, not the Microsoft Store versions.
3. Plug in the iPhone, unlock it and tap **Trust**.
4. In Sideloadly, drop in `Ferry.ipa`, enter your Apple ID and press **Start**.
5. On the iPhone, open **Settings > General > VPN & Device Management**, tap your Apple ID
   and then **Trust**.
6. Open **Settings > Privacy & Security > Developer Mode**, turn it on and restart.

With a free Apple ID the app stops opening after 7 days. Install it again the same way, or
let Sideloadly refresh it automatically; your pairing and files stay. With a paid Apple
developer account ($99 a year) it lasts a year.

## Use

1. Open Ferry on both, then plug in the cable or join the same Wi-Fi.
2. The first time, both screens show a six-digit code. If they match, tap **Allow** on the
   iPhone. After that they connect by themselves.

| To move | Do this |
|---------|---------|
| iPhone to PC | On the PC, pick photos or files and choose **Copy to this PC**. Or tap **Send photos** or **Send files** on the iPhone. |
| PC to iPhone | Drop files or folders on the PC window. Pictures and videos go to Photos, the rest to the Files app under **On My iPhone > Ferry**. |

Keep Ferry open on the iPhone while it copies. iOS pauses apps about 30 seconds after you
leave them; the copy continues when you come back.

## Permissions

| Where | Permission | What it is for | If you say no |
|-------|------------|----------------|---------------|
| iPhone | Trust This Computer | The USB cable | Only Wi-Fi works |
| iPhone | Photos, full access | Showing and copying your photos, saving pictures from the PC | Files still work. "Limit Access" shows only the photos you pick |
| iPhone | Local Network | Finding each other on Wi-Fi | The cable still works |
| iPhone | Developer Mode, and trusting your Apple ID | Opening an app from outside the App Store | The app does not start |
| PC | None | The PC always calls the iPhone, so there is no firewall question and no administrator password | |

You can change the Photos and Local Network answers later on the iPhone in **Settings > Apps >
Ferry** (iOS 17: **Settings > Ferry**).

Everything goes directly from one device to the other, encrypted. There is no account and no
server. Ferry cannot reach messages, call history, WhatsApp chats or other apps' data, because
iOS does not let any app read those.

## If it does not connect

- **The PC says "iPhone plugged in":** open Ferry on the iPhone.
- **The PC does not notice the cable:** unlock the iPhone and tap Trust. Try another cable,
  as some only charge. Install iTunes or Apple Devices.
- **Wi-Fi does not find the iPhone:** check that both use the same network, and Local Network
  in the iPhone's settings for Ferry. Guest networks and some routers keep devices apart. You can also
  type the address from Ferry's settings on the iPhone into Ferry's settings on the PC.
- **Photos are missing on the PC:** give Ferry full access to Photos in the iPhone's
  settings for Ferry.
- **A photo fails to copy:** it may only be in iCloud. The iPhone downloads it first and needs
  the internet for that.

## For developers

| Folder | Contents |
|--------|----------|
| `ios/` | The iPhone app, Swift and SwiftUI. `project.yml` generates the Xcode project with [XcodeGen](https://github.com/yonaskolb/XcodeGen) |
| `windows/` | The PC app, C# and WPF: `Ferry.Core` (engine), `Ferry.App` (window), `Ferry.Probe` (test tool), `Ferry.Tests` |
| `docs/PROTOCOL.md` | How the two talk to each other |

```
dotnet test windows/Ferry.Tests
dotnet publish windows/Ferry.App -r win-x64 -o publish
dotnet run --project windows/Ferry.Probe -- check --cable    real transfers with a plugged-in iPhone
ios/check.sh 18                                              real transfers with an iPhone simulator, on a Mac
```

To work on the PC app without a phone, run `ferry-probe demo` and start Ferry with the
`FERRY_USBMUX` address it prints. `FERRY_HOME` keeps settings in another folder and
`FERRY_THEME` is `light` or `dark`.

Every push to `main` builds both apps on GitHub, runs all of these tests and updates the
downloads above.
