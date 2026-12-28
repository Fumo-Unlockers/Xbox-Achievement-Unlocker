# Xbox Achievement Unlocker

![GitHub contributors][contributors-badge]
![GitHub forks][forks-badge]
![GitHub stars][stars-badge]
![GitHub issues][issues-badge]
![GitHub release][release-badge]

[Join our Discord][discord-invite]

Unlock achievements on Microsoft/Xbox games with ease. This tool is inspired by the functionality of Steam Achievements Manager and is completely free to use.

## Table of Contents

- [Xbox Achievement Unlocker](#xbox-achievement-unlocker)
  - [Table of Contents](#table-of-contents)
  - [About Xbox Achievement Unlocker](#about-xbox-achievement-unlocker)
  - [How It Works](#how-it-works)
  - [Requirements](#requirements)
  - [Features](#features)
  - [Screenshots](#screenshots)
  - [Events Guide](#events-guide)
  - [Responsible Use](#responsible-use)
  - [Join Our Discord Server](#join-our-discord-server)
  - [License](#license)
  - [Sponsors](#sponsors)
    - [ziqnr](#ziqnr)

## About Xbox Achievement Unlocker

Many paid services offer to unlock a full game's achievements on your account. Xbox Achievement Unlocker is a free alternative that does not add gamerscore from arbitrary games and does not charge you.

## How It Works

You sign in with your Microsoft account and the tool exchanges that session for the tokens it needs: a session token for the achievements API and an events token for event-based achievements. It then pulls your games and achievements from Xbox and sends the unlock requests server-side. For event-based games it sends the same telemetry events the game itself sends, with values shaped to each achievement's criteria.

## Requirements

- [.NET 9 Desktop Runtime (Windows)](https://dotnet.microsoft.com/en-us/download/dotnet/9.0)
- [New Xbox app](https://apps.microsoft.com/store/detail/xbox/9MV0B5HZVK9Z)

## Features

- Sign in with your Microsoft account
- Obtain a list of games from the user or any selected XUID
- Unlock achievements for any Title Managed game
- Event-based achievement unlocking with an automatic events token (verified captures as fallback)
- Spoof time in any game
- Automatically spoof time in the currently viewed game
- Automatic updates
- Search TA and use the Xbox API to get the titleID for any game with a store page

## Screenshots

| Home | Events settings | Achievements |
| --- | --- | --- |
| ![Home](Doc/screenshots/home.png) | ![Events settings](Doc/screenshots/events-settings.png) | ![Achievements](Doc/screenshots/achievements.png) |

*Captured with Privacy Mode enabled.*

## Events Guide

Event-based achievements work out of the box: sign in, press **Refresh Event Token** on the Settings page, and unlock from the Achievements page. See [Events](./Doc/Events.md) for the full guide, the token classes, and troubleshooting.

## Responsible Use

This tool exists for inspection and education. It shows how Xbox achievements and game telemetry work, and it unlocks achievements on accounts you own.

Use it the way you would use the game:

- Mimic real usage. Unlock achievements in an order and pace that playing the game could produce. Unlock a story achievement before its prerequisites, not after.
- Do not unlock millions of achievements at once. Bulk unlocks across hundreds of titles in one session are the behavior most likely to get attention.
- Do not use the tool on accounts you do not own, and do not sell unlocks.

Microsoft can change its policy or its enforcement at any time. We cannot predict that, and we do not control it. If you use the tool carelessly, your account may face Xbox enforcement actions, and we are not responsible for the outcome. Out-of-order unlocks, timestamps that do not line up, and unlocks that no longer make sense next to your play history are on you. Check what you are about to send before you send it.

## Join Our Discord Server

Join our [Discord server][discord-invite] for updates and discussions.

## License

The UI for this program was built on top of the WPF-UI Fluent template as of [this commit](https://github.com/lepoco/wpfui/tree/c8cd75f6f82414a52a94d2a55fe2a21dd5db83d7) which is MIT licensed. Any and all modifications and/or additions to this template are GNU GPL licensed. You can find a copy of the licenses [here][LICENSE] and [here][MIT-LICENSE].
This tool uses the XboxAuthNet library which is also MIT licensed

## Sponsors

Thanks very much to all of my sponsors. Below are messages included as one of the sponsorship rewards

### ziqnr

"I have brain damage" - [ziqnr](https://github.com/ziqnr) 2024


[contributors-badge]: https://img.shields.io/github/contributors/ItsLogic/Xbox-Achievement-Unlocker?style=for-the-badge
[contributors-url]: https://github.com/ItsLogic/Xbox-Achievement-Unlocker/graphs/contributors
[forks-badge]: https://img.shields.io/github/forks/ItsLogic/Xbox-Achievement-Unlocker?style=for-the-badge
[forks-url]: https://github.com/ItsLogic/Xbox-Achievement-Unlocker/network/members
[stars-badge]: https://img.shields.io/github/stars/ItsLogic/Xbox-Achievement-Unlocker?style=for-the-badge
[stars-url]: https://github.com/ItsLogic/Xbox-Achievement-Unlocker/stargazers
[issues-badge]: https://img.shields.io/github/issues/ItsLogic/Xbox-Achievement-Unlocker?style=for-the-badge
[issues-url]: https://github.com/ItsLogic/Xbox-Achievement-Unlocker/issues
[release-badge]: https://img.shields.io/github/v/release/ItsLogic/Xbox-Achievement-Unlocker?style=for-the-badge
[release-url]: https://github.com/ItsLogic/Xbox-Achievement-Unlocker/releases
[discord-id]: https://img.shields.io/discord/1013602813093359657?logo=discord&style=for-the-badge
[discord-invite]: https://discord.gg/ugDvSw7cns
[WPF-Commit]: https://github.com/lepoco/wpfui/tree/c8cd75f6f82414a52a94d2a55fe2a21dd5db83d7
[LICENSE]:LICENSE
[MIT-LICENSE]:LICENSE.MIT
