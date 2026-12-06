# VidBox Privacy Policy

**Effective date:** December 2, 2026

VidBox is a desktop app that shows a game console's video from a capture card or a GL.iNet GLKVM device, with
optional NVIDIA frame generation, upscaling and neural rendering, and optional Discord Rich Presence from your Xbox
activity. It's developed by retr0gr4d3 (https://github.com/retr0gr4d3/VidBox). This policy explains what VidBox
does with your information.

**In short:** VidBox has no servers, accounts, analytics, ads or telemetry. Everything it keeps stays on your
computer. It sends information to other services only for the features you turn on, and only as described below.
Nobody sells or shares your information.

## What VidBox stores on your computer

VidBox keeps these files in its settings folder: `%APPDATA%\VidBox` on Windows, `~/Library/Application
Support/VidBox` on macOS, and `~/.config/VidBox` on Linux.

| What | Why | How it's protected |
| --- | --- | --- |
| Settings (`settings.json`, `presence.json`) | Your choices: capture device, video options, which presence details to show | Plain file in your user folder |
| GLKVM address, user name and certificate fingerprint | To reconnect to your GLKVM device | Plain file in your user folder |
| GLKVM password, only if you choose "Remember password" | To sign in to your GLKVM device automatically | Encrypted for your user account (Windows DPAPI, macOS Keychain, Linux Secret Service) |
| OpenXBL API key, only if you enter one (`openxbl-key.bin`) | To read your Xbox activity through OpenXBL | Encrypted for your Windows user account (DPAPI). On Linux and macOS, a file only your user account can read |
| Logs (`vidbox.log`, `presence.log`, `ui-errors.log`) | To diagnose problems | Plain files. `presence.log` can contain your gamertag and the names of games you play. It's overwritten every time VidBox starts |
| NVIDIA NGX data (`ngx` folder) | Working files of NVIDIA's DLSS runtime, if you use Neural Rendering | Plain files |

Your video and audio are processed on your computer only, in memory. VidBox doesn't record, save or upload them.

You can delete all of this at any time by deleting the settings folder. "Forget saved password" removes the GLKVM
password, and "Remove key" removes the OpenXBL API key.

## What VidBox sends, and to whom

### Your GLKVM device (GLKVM mode)

VidBox connects only to the device address you enter. It sends your GLKVM user name and password to sign in, and
then keyboard and mouse input to control the console. It receives video and audio from the device. The connection
uses HTTPS, and VidBox pins the device's certificate. VidBox doesn't use any internet relay or STUN/TURN server for
this connection.

### OpenXBL, Microsoft and Xbox Live (only if you turn on Discord presence and enter an OpenXBL key)

VidBox reads your Xbox activity through [OpenXBL](https://xbl.io), an independent third-party service that isn't run by the
developer of VidBox or by Microsoft. You sign in to OpenXBL on its own website with your Microsoft account and
create a personal API key there. VidBox never sees your Microsoft password. You give VidBox only that API key, and
VidBox sends it to OpenXBL with each request.

While Discord presence is on and VidBox is open, VidBox asks OpenXBL for the following, which OpenXBL fetches from
Microsoft's Xbox Live services for your account:

- **Your profile:** gamertag, Xbox user ID (XUID), gamerscore and gamer picture
- **Your presence:** whether you're online, which game or app is open on which device, and the game's status text
  (for example the mode or map), if the game reports one
- **Your game history:** the games you've played, with their names, art and your achievement and gamerscore
  progress (VidBox uses only the entry for the game you're playing)
- **The current game's store listing:** to link to it on xbox.com

VidBox checks your presence about every 30 seconds (more often on a paid OpenXBL plan) and the game's details when
the game changes and every 10 minutes. It also downloads the game's art from Microsoft's servers to show in the app.
This data is kept in memory only, except that `presence.log` notes the games and errors. VidBox never writes
anything to your Xbox account.

OpenXBL handles your requests and your Microsoft sign-in under its own terms and privacy policy, available at
https://xbl.io. Microsoft handles the underlying Xbox Live requests under the
[Microsoft Privacy Statement](https://privacy.microsoft.com/privacystatement). You can revoke OpenXBL's access to
your Microsoft account at https://account.live.com/consent/Manage, and delete or regenerate your API key on the
OpenXBL dashboard.

### Discord (only if you turn on Discord presence)

VidBox talks to the Discord app running on your computer through Discord's local connection. It doesn't contact
Discord's servers itself. It sends your activity, which can include:

- the game's name and art
- the game's status text
- your achievement and gamerscore progress
- how long you've been playing
- your gamertag, gamer picture, device and total gamerscore
- VidBox's output resolution and frame rate, if you choose to show them
- a link to the game on xbox.com

You choose which of these to show in Settings. The Discord app then shows this activity on your Discord profile to
other people, according to your Discord settings and the [Discord Privacy Policy](https://discord.com/privacy).
Discord loads the game art and gamer picture from Microsoft's servers. Turning presence off, closing VidBox or
removing your OpenXBL key clears the activity.

### NVIDIA

NVIDIA's Video Effects SDK and DLSS (NGX) run on your computer, through your NVIDIA graphics driver. VidBox doesn't
send any data to NVIDIA. Your NVIDIA driver and software may contact NVIDIA on their own, for example to check for
updates, under [NVIDIA's privacy policy](https://www.nvidia.com/en-us/about-nvidia/privacy-policy/).

### Your internet connection

Any service VidBox contacts (OpenXBL, Microsoft's image servers, and your GLKVM device) sees your IP address, as
with any internet connection.

## What VidBox doesn't do

- It doesn't collect analytics, usage statistics or crash reports, and it doesn't contact any server run by the
  developer.
- It uses your OpenXBL key only for the requests listed above. It doesn't use the key to read your friends,
  messages or anything else that OpenXBL offers.
- It doesn't show ads or sell, rent or trade any information.
- It doesn't access your Xbox friends list, messages, purchases, payment details, contacts or location.
- It doesn't record or upload your gameplay video or audio.

## Children

VidBox isn't directed at children under 13 and doesn't knowingly collect information from them.

## Your choices and rights

All of VidBox's data about you is on your own computer, under your control. You can view it, change it or delete
it as described in "What VidBox stores on your computer". To stop all sharing with OpenXBL and Discord, turn off
Discord presence and click "Remove key".

Information that OpenXBL, Microsoft or Discord hold about you is covered by their privacy policies, linked above.

## Changes

If VidBox starts handling information differently, this policy will be updated in this file, with a new effective
date. The file's history on GitHub shows every change.

## Contact

Questions or requests: open an issue at https://github.com/retr0gr4d3/VidBox/issues.
