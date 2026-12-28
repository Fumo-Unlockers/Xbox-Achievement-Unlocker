# Events Guide

XAU unlocks event-based achievements in two steps: it mints an events token from your signed-in Microsoft session, then sends the achievement events your game listens for. This guide covers both, plus the advanced material for adding support for new games.

## Contents

- [Quick start](#quick-start)
- [FAQ](#faq)
- [Reporting a broken event set](#reporting-a-broken-event-set)
- [Token reference](#token-reference)
- [Viewing events (advanced)](#viewing-events-advanced)
- [Sending events (advanced)](#sending-events-advanced)
- [Adding your own game (advanced)](#adding-your-own-game-advanced)

## Quick start

You need XAU running as administrator and a Microsoft account signed in on the Home page. The tool handles the events token itself.

1. **Sign in.** On the Home page, press Login and complete the Xbox sign-in. The profile panel shows your account when it succeeds.

   ![Home](screenshots/home.png)
2. **Mint an events token.** Open Settings and find the *Events Token Settings* card. Press **Refresh Event Token**. The status line shows the token class (`OAuthSession`) and its expiry.

   ![Events token settings](screenshots/events-settings.png)
3. **Open the game.** Pick an event-based game in the Achievements page. Supported titles come from the Events dataset, which the tool updates automatically.
4. **Unlock.** Select an achievement and run the unlock. For event-based titles the app shows **"Sent - waiting for Xbox to process..."**, polls the achievements API, and only reports *Achievement Unlocked* once Xbox confirms it. If Xbox does not credit the unlock within 90 seconds, it reports **"Sent but not credited - see log"** and leaves the achievement unlocked, so you can retry.

   ![Achievements](screenshots/achievements.png)

### Reading the status line

The status line next to the buttons shows three things: the token class, its expiry, and if the token may fire.

| Token class | Meaning |
|---|---|
| `OAuthSession` | Minted from your Microsoft session. Event fires allowed. |
| `CapturedPartyVerified` | Captured from game traffic and verified against the events party. Event fires allowed. |
| `CapturedGameSession` | Captured, but its origin could not be verified. Event fires **blocked**. |
| `CacheExchange` | From the Gaming Services cache. Event fires **blocked**. |
| `Unknown (manually supplied)` | Pasted in by hand. Event fires allowed. |

The blocked classes exist because Xbox accepts those tokens with an HTTP 200 but silently drops the unlock. The app refuses to fire on them instead of telling you an achievement unlocked when it did not.

### The Solitaire fallback

If you cannot sign in, **Get Solitaire Token (fallback)** launches Solitaire and captures tokens from its traffic while you play during a 15-second window. The capture verifies every candidate against the events party before use. A wrong-class token is rejected instead of failing silently later. The capture needs administrator rights. It is a fallback only: the app never launches Solitaire on its own, and the refresh path needs no game at all.

## FAQ

**XAU says "Achievement Unlocked" but the achievement stays locked.**
You are on an older build whose captured token was the wrong class. Xbox accepts it with a 200 but drops the unlock. Sign in and use **Refresh Event Token**, or update to a build with party verification.

**The status says "Captured, but its party could not be verified - event fires BLOCKED."**
The capture ran before you signed in, so the app had no reference token to verify against. Sign in on the Home page, then use Refresh Event Token or re-run the capture.

**The status says a token is valid, but the unlock does not save.**
Check the class in the status line. Only `OAuthSession`, `CapturedPartyVerified`, and `Unknown` may fire. If the class shows BLOCKED, re-acquire the token.

**Do I need Wireshark or Frida?**
No. Older versions of this guide had you copy your events token out of a Wireshark capture. The tool mints its own token now, so that workflow is gone. Wireshark and Frida are only for the advanced workflow: reading raw events from a game to add support for it.

**The old guide said to grab the token from Wireshark - should I still do that?**
No. That method stopped being reliable when Xbox changed the certificate its game telemetry uses, and a copied token can carry capture artifacts that make Xbox drop it silently. Press **Refresh Event Token** instead.

**Unlocks stopped working / the token misbehaves.**
Clear the token and refresh it: empty the Events Token box in Settings (this clears the held token), press **Refresh Event Token**, and try again. This fixes most stale-token states; if Clear Auth Cache was involved, sign in again on the Home page first and then refresh the token.

**Why does the unlock say "sent" instead of "unlocked"?**
The events endpoint accepts an event and then processes it asynchronously. A 200 response does not prove the achievement credited, so the app polls the achievements API before reporting success.

## Reporting a broken event set

The Events dataset is community-maintained, and some entries are imperfect. An achievement may fire but never credit, credit out of order, or credit before you earn it fairly. If you hit one of these, open an issue on the [XAU-Events repository](https://github.com/Fumo-Unlockers/XAU-Events/issues) so the entry gets fixed for everyone.

Before you file, verify the problem on a throwaway account if you can. A clean account removes the two most common false leads: a stale token, and unlock history from earlier attempts.

1. Create or pick an Xbox account that owns the game and has no achievements in it.
2. Sign in with that account on the Home page and press **Refresh Event Token**.
3. Open the game on the Achievements page and fire the achievement that misbehaves.
4. Wait for the status line to finish, then check the achievement on the account from another device or the Xbox app. A "sent but not credited" result after several minutes is a real data problem, not a slow server.

Include this in the issue:

- The game name and its title ID (the Achievements page shows it).
- The achievement name and the number the tool unlocked for it.
- What happened: never credited, credited out of order, or credited without the required progress.
- Say if you reproduced it on a fresh account, and if not, why you could not.

Do not paste tokens, XUIDs, or gamertags into the issue. The title ID, the achievement ID, and the description of the behavior are enough.

## Token reference

The events token is an `XBL3.0` authorization header bound to the `events.xboxlive.com` relying party. The telemetry endpoint accepts tokens for other relying parties without error, which is why a wrong-class token looks valid and fails silently. The tool classifies every token it holds and blocks the classes Xbox drops.

Two acquisition paths:

- **Refresh Event Token** exchanges your Microsoft session for an events-party ticket (device proof-of-possession, user authentication, XSTS). Deterministic and needs no game.
- **Get Solitaire Token** captures game traffic over ETW and verifies each candidate's certificate. Works only while the game is running and sending telemetry.

You clear and re-acquire both from the Settings page. The auto-refresh setting re-mints on the same path as the refresh button and never launches a capture.

## Viewing events (advanced)

This section is for adding support for new games. You do not need it to use the unlocker.

Each game has its own set of events that can modify stats. An event from Forza Horizon 3, activated when you purchase a car, as an example. The event is called `Microsoft.XboxLive.T1289871275.CarAddedToGarage`. The `T1289871275` part is the letter T followed by the game's TitleID. Most data outside of the Data section is not required to be valid, as you can see from the Anonymising Events section. Events require additional authentication, which is explained in the "Sending Events" section.

### Anonymising events

Events contain identifying information you must remove before you share them on the events database repository. The first example is an event straight from a capture. The second is the same event prepared for the repository.

#### Raw event

```json
{
  "ver": "4.0",
  "name": "Microsoft.XboxLive.T1289871275.CarAddedToGarage",
  "time": "2024-04-07T01:11:53.6748551Z",
  "iKey": "o:0890af88a9ed4cc886a14f5e174a2827",
  "ext": {
    "utc": {
      "shellId": 281572416699236352,
      "eventFlags": 514,
      "pgName": "XBOX",
      "flags": 880804513,
      "epoch": "903317",
      "seq": 807
    },
    "privacy": { "isRequired": false },
    "metadata": {
      "f": {
        "baseData": {
          "f": {
            "properties": {
              "f": {
                "BuildNum": 4,
                "CarId": 4,
                "IsHorizonEdition": 4,
                "NumCarsInGarage": 4,
                "Track": 4
              }
            }
          }
        }
      },
      "policies": 0
    },
    "os": {
      "bootId": 284,
      "name": "Windows",
      "ver": "10.0.22621.3296.amd64fre.ni_release.220506-1250",
      "expId": "RS:1B54D,MD:283BAEF,ME:28279A6,MD:2A69053,MD:255521A"
    },
    "app": {
      "id": "U:Microsoft.OpusPG_1.0.125.2_x64__8wekyb3d8bbwe!OpusReleaseFinal",
      "ver": "1.0.125.2_x64_!2018/06/05:22:52:33!60EF05C!forza_x64_release_final.exe",
      "is1P": 1,
      "asId": 898
    },
    "device": {
      "localId": "s:0039DA16-8F86-463F-9EBE-CB0619831735",
      "deviceClass": "Windows.Desktop"
    },
    "protocol": {
      "devMake": "Micro-Star International Co., Ltd.",
      "devModel": "MS-7E06",
      "ticketKeys": ["21171495"]
    },
    "user": { "localId": "w:EFEB6F6A-3B57-C3DA-5A6B-B5908C25B28C" },
    "loc": { "tz": "+01:00" }
  },
  "data": {
    "baseType": "Microsoft.XboxLive.InGame",
    "baseData": {
      "name": "CarAddedToGarage",
      "serviceConfigId": "19020100-9575-4c2b-9916-3d664ce1dfab",
      "playerSessionId": "DBF9D623-02F2-4CAB-866E-EDF6908C9491",
      "titleId": "1289871275",
      "userId": "REPLACEXUID",
      "ver": 1,
      "properties": {
        "BuildNum": 156858,
        "CarId": 302,
        "IsHorizonEdition": 0,
        "NumCarsInGarage": 20,
        "Track": 552
      }
    }
  }
}
```

#### Anonymised event

```json
{
  "ver": "4.0",
  "name": "Microsoft.XboxLive.T1289871275.CarAddedToGarage",
  "time": "REPLACETIME",
  "iKey": "o:0890af88a9ed4cc886a14f5e174a2827",
  "ext": {
    "utc": {
      "shellId": 1,
      "eventFlags": 1,
      "pgName": "XBOX",
      "flags": 1,
      "epoch": "1",
      "seq": REPLACESEQ
    },
    "privacy": { "isRequired": false },
    "metadata": {
      "f": {
        "baseData": {
          "f": {
            "properties": {
              "f": {
                "BuildNum": 1,
                "CarId": 1,
                "IsHorizonEdition": 1,
                "NumCarsInGarage": 1,
                "Track": 1
              }
            }
          }
        }
      },
      "policies": 0
    },
    "os": { "bootId": 1, "name": "1", "ver": "1", "expId": "1" },
    "app": {
      "id": "U:Microsoft.OpusPG_1.0.125.2_x64__8wekyb3d8bbwe!OpusReleaseFinal",
      "ver": "1.0.125.2_x64_!2018/06/05:22:52:33!60EF05C!forza_x64_release_final.exe",
      "is1P": 1,
      "asId": 1
    },
    "device": {
      "localId": "s:11111111-1111-1111-1111-111111111111",
      "deviceClass": "Windows.Desktop"
    },
    "protocol": { "devMake": "1", "devModel": "1", "ticketKeys": ["1"] },
    "user": { "localId": "w:11111111-1111-1111-1111-111111111111" },
    "loc": { "tz": "+01:00" }
  },
  "data": {
    "baseType": "Microsoft.XboxLive.InGame",
    "baseData": {
      "name": "CarAddedToGarage",
      "serviceConfigId": "19020100-9575-4c2b-9916-3d664ce1dfab",
      "playerSessionId": "11111111-1111-1111-1111-111111111111",
      "titleId": "1289871275",
      "userId": "REPLACEXUID",
      "ver": 1,
      "properties": {
        "BuildNum": 156858,
        "CarId": 302,
        "IsHorizonEdition": 0,
        "NumCarsInGarage": 20,
        "Track": 552
      }
    }
  }
}
```

### Prerequisites

To read raw events you need to decrypt the game's TLS traffic: Frida to extract TLS keys from LSASS, and Wireshark to read the capture.

Install Frida with pip:

```
pip install frida-tools
```

See the Frida repository for other install methods: https://github.com/frida/frida

> [!WARNING]
> On Windows 11, hardware-enforced stack protection protects LSASS. Disable it before you continue:
>
> 1. Open Windows Security.
> 2. App & Browser Control > Exploit Protection > Programme Settings.
> 3. Press the plus, select program by name, and enter `lsass.exe`.
> 4. Scroll down to `Hardware Enforced Stack Protection` and disable it.
>
> ![Exploit protection settings](Settings.png)

Download the key-extraction script from the Frida scripts repository: https://raw.githubusercontent.com/ngo/win-frida-scripts/master/lsasslkeylog-easy/keylog.js

Install Wireshark from https://www.wireshark.org/download.html. Create an empty `C:\keylog.log`. In Wireshark under Preferences > Protocols > TLS, set the *(Pre)-Master-Secret log filename* to that file.

1. Install Wireshark using the installer on the website.
2. Create an empty file on the root of your C: drive: `C:\keylog.log`.
3. Open Wireshark and go to Edit > Preferences.
4. Click on Name Resolution and make sure your settings look like this:

   ![Wireshark name resolution settings](Wireshark1.png)

5. Go to Protocols > TLS and select `C:\keylog.log` as the (Pre)-Master-Secret log filename.

### Reading events from a game

1. Open an administrator terminal.
2. Run Frida with the key-extraction script: `frida lsass.exe -l \Path\To\keylog.js`. You should see output like this:

   ![Frida attached to lsass](Frida1.png)

3. Open Wireshark and select your network interface.
4. Put the following string into your filter box: `tls && http2 && ip.dst_host contains "cloudapp.azure.com"`.
5. Open your game of choice and start doing things. Requests to a few cloudapp.azure.com domains appear in the capture:

   ![Wireshark capture](Wireshark2.png)

6. Now click on "DATA" and navigate to `Uncompressed entity body`. You can read the events from there.

## Sending events (advanced)

This section assumes you already understand the event format. Any HTTP client works. The examples use the Thunder Client extension for VS Code.

### Headers

Not all headers are required. Only `tickets` and `authxtoken` change per request. Every other header shown here is static.

![Thunder Client headers](Thunder1.png)

### Body

Do not format the JSON body: the endpoint rejects formatted JSON with a parsing error, so minify before you send. Increment the `seq` value after every send. The increment does not need to be 1, so if you lose your place, add 100 or 1000.

### Errors

The endpoint reports formatting errors and stays quiet otherwise. Expired auth tokens and a stale `seq` both fail silently with a 200 response and the same `acc: 1` body a success returns.

## Adding your own game (advanced)

The tool supports manually defined achievement criteria. A game needs a template and a set of criteria per achievement.

### Good luck achievements

These achievements work like title-based games and only need an achievement ID in a generic "achievement unlocked" event. This is the data section of a Gears of War 4 event called `Microsoft.XboxLive.T552499398.UnlockAchievement`:

```json
"data": {
    "baseType": "Microsoft.XboxLive.InGame",
    "baseData": {
      "name": "UnlockAchievement",
      "serviceConfigId": "780f0100-3c66-41ff-b8cc-964f20ee78c6",
      "playerSessionId": "11111111-1111-1111-1111-111111111111",
      "titleId": "552499398",
      "userId": "REPLACEXUID",
      "ver": 1,
      "properties": {
        "AchievementID": 1,
        "MatchId": "Front End",
        "MatchJoinId": 0
      },
      "measurements": {
        "ProgressPercent": 1
      }
    }
  }
```

These achievements are simple to support: try every AchievementID, note which achievements unlock, and write the criteria from that.

### Bad luck achievements

These achievements need specific stats and usually carry multiple requirements per achievement. This is the data section of a Halo MCC event called `Microsoft.XboxLive.T1144039928.MissionCompleted`, a generic mission-complete event that covers most mission achievements for the game:

```json
"data": {
    "baseType": "Microsoft.XboxLive.InGame",
    "baseData": {
      "name": "MissionCompleted",
      "serviceConfigId": "77290100-225e-4768-9373-98164430a9f8",
      "titleId": "1144039928",
      "userId": "REPLACEXUID",
      "properties": {
        "Coop": 0,
        "DatePlayedUTC": 133577376536650000,
        "DifficultyId": 1,
        "GameCategoryId": 18,
        "HaloTitleId": "HaloReach",
        "Kills": 358,
        "MapId": 179,
        "MissionScore64": 235767,
        "NumPlayers": 1,
        "Penalties": 0,
        "PlayerSectionStats": "{\\\"scores\\\":[0.0,0.0,1553.0,2669.0,3398.0],\\\"interpolatedScores\\\":[0.0,0.0,4659.0,7995.43408203125,7169.02197265625],\\\"times\\\":[0,1,2,3,4],\\\"sectionIDs\\\":[652215696,534971578,329253778,976357054,976684729],\\\"deaths\\\":0,\\\"numPlayers\\\":1,\\\"skullMask\\\":0,\\\"skullCount\\\":0}",
        "SkullUsedFlags": 0,
        "TimePlayedMS": 92356,
        "TotalCoopMissionsComplete": 0,
        "TotalSoloMissionsComplete": 2
      },
      "measurements": {
        "Multiplier": 2.35,
        "SkullMultiplier": 1
      }
    }
  }
```

The data section carries a lot, but each achievement needs only part of it. Mission completion needs the correct `MapId`. The par-score achievement also needs a `MissionScore64` above the par score. The par-time achievement needs a `TimePlayedMS` under the par time. The same event plausibly covers LASO and kill-related achievements.

### Preparing a template

Each game needs a template. Anonymise a captured event as shown above, then decide which values each achievement needs and replace them with criteria placeholders.

### Preparing the criteria

Criteria replace strings inside the template. The tool applies them top to bottom, so a later replacement can rewrite data an earlier one placed.

#### Standard replace

Replaces a placeholder with a fixed value. Example from Halo MCC achievement 900:

```json
"Replacement1": {
          "ReplacementType": "Replace",
          "Target": "REPLACEMAPID",
          "Replacement": 179
        },
```

#### Range replace (int)

Replaces a placeholder with a random integer in a range. Used where the same values across users would look wrong, and for achievements with score windows. Example from Halo MCC achievement 900:

```json
"Replacement3": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEMISSIONSCORE",
          "Min": 12750,
          "Max": 14999
        },
```

#### Range replace (float)

The same, for floating-point values. Example from Halo MCC achievement 900:

```json
"Replacement5": {
          "ReplacementType": "RangeFloat",
          "Target": "REPLACEMULTIPLIER",
          "Min": 1,
          "Max": 2
        },
```

#### Special replacements

Required by the tool, or exceptions for data the tool cannot produce otherwise:

- `REPLACEXUID` (required)
- `REPLACETIME` (required)
- `REPLACESEQ` (required)
- LDAP timestamp (exception, created for the Halo MCC mission-completion timestamp)

#### Ordering criteria

The tool applies criteria from the top of the file downward. Order matters when a replacement writes text that a later replacement targets.

### Example: good luck achievement

This example adds Gears of War 4.

#### Step 1. Capture an achievement event and anonymise it

```json
{
    "ver": "4.0",
    "name": "Microsoft.XboxLive.T552499398.UnlockAchievement",
    "time": "REPLACETIME",
    "iKey": "o:0890af88a9ed4cc886a14f5e174a2827",
    "ext": {
        "utc": {
            "shellId": 1,
            "eventFlags": 1,
            "pgName": "XBOX",
            "flags": 1,
            "epoch": "1",
            "seq": REPLACESEQ
        },
        "privacy": { "isRequired": false },
        "metadata": {
            "f": {
                "baseData": {
                    "f": {
                        "properties": {
                            "f": {
                                "AchievementID": 1,
                                "MatchJoinId": 1
                            }
                        },
                        "measurements": {
                            "f": {
                                "ProgressPercent": 1
                            }
                        }
                    }
                }
            },
            "policies": 0
        },
        "os": { "bootId": 1, "name": "1", "ver": "1", "expId": "1" },
        "app": {
            "id": "U:Microsoft.SpartaUWP_14.4.0.2_x64__8wekyb3d8bbwe!GearGameShippingPublic",
            "ver": "14.4.0.2_x64_!2019/06/27:23:38:26!9474C5E!geargame.exe",
            "is1P": 1,
            "asId": 1
        },
        "device": {
            "localId": "s:11111111-1111-1111-1111-111111111111",
            "deviceClass": "Windows.Desktop"
        },
        "protocol": { "devMake": "1", "devModel": "1", "ticketKeys": ["1"] },
        "user": { "localId": "s:11111111-1111-1111-1111-111111111111" },
        "loc": { "tz": "00:00" }
    },
    "data": {
        "baseType": "Microsoft.XboxLive.InGame",
        "baseData": {
            "name": "UnlockAchievement",
            "serviceConfigId": "780f0100-3c66-41ff-b8cc-964f20ee78c6",
            "playerSessionId": "11111111-1111-1111-1111-111111111111",
            "titleId": "552499398",
            "userId": "REPLACEXUID",
            "ver": 1,
            "properties": {
                "AchievementID": 4,
                "MatchId": "11111111-1111-1111-1111-111111111111",
                "MatchJoinId": 0
            },
            "measurements": {
                "ProgressPercent": 1
            }
        }
    }
}
```

#### Step 2. Find the important values

The `AchievementID` is 4. The API shows this matches the Triple Play achievement, ID 70.

#### Step 3. Create the template

`AchievementID` is the only value that matters, so the template replaces it with a placeholder:

```json
{
    "ver": "4.0",
    "name": "Microsoft.XboxLive.T552499398.UnlockAchievement",
    "time": "REPLACETIME",
    "iKey": "o:0890af88a9ed4cc886a14f5e174a2827",
    "ext": {
        "utc": {
            "shellId": 1,
            "eventFlags": 1,
            "pgName": "XBOX",
            "flags": 1,
            "epoch": "1",
            "seq": REPLACESEQ
        },
        "privacy": { "isRequired": false },
        "metadata": {
            "f": {
                "baseData": {
                    "f": {
                        "properties": {
                            "f": {
                                "AchievementID": 1,
                                "MatchJoinId": 1
                            }
                        },
                        "measurements": {
                            "f": {
                                "ProgressPercent": 1
                            }
                        }
                    }
                }
            },
            "policies": 0
        },
        "os": { "bootId": 1, "name": "1", "ver": "1", "expId": "1" },
        "app": {
            "id": "U:Microsoft.SpartaUWP_14.4.0.2_x64__8wekyb3d8bbwe!GearGameShippingPublic",
            "ver": "14.4.0.2_x64_!2019/06/27:23:38:26!9474C5E!geargame.exe",
            "is1P": 1,
            "asId": 1
        },
        "device": {
            "localId": "s:11111111-1111-1111-1111-111111111111",
            "deviceClass": "Windows.Desktop"
        },
        "protocol": { "devMake": "1", "devModel": "1", "ticketKeys": ["1"] },
        "user": { "localId": "s:11111111-1111-1111-1111-111111111111" },
        "loc": { "tz": "00:00" }
    },
    "data": {
        "baseType": "Microsoft.XboxLive.InGame",
        "baseData": {
            "name": "UnlockAchievement",
            "serviceConfigId": "780f0100-3c66-41ff-b8cc-964f20ee78c6",
            "playerSessionId": "11111111-1111-1111-1111-111111111111",
            "titleId": "552499398",
            "userId": "REPLACEXUID",
            "ver": 1,
            "properties": {
                "AchievementID": "REPLACECRITERIA1",
                "MatchId": "11111111-1111-1111-1111-111111111111",
                "MatchJoinId": 0
            },
            "measurements": {
                "ProgressPercent": 1
            }
        }
    }
}
```

Save this file as the TitleID, `552499398.json`.

#### Step 4. Register the game in Data.json

Open `Data.json` and check if `552499398` is already in `SupportedTitleIDs`. If not, add the title ID and create a section for the game:

```json
"SupportedTitleIDs": [
    1144039928,
    552499398
  ]
```

```json
"552499398": {
    "FullySupported": false,
    "Achievements": {
    }
  }
```

#### Step 5. Add the achievement criteria

ID 70 maps to event ID 4:

```json
"552499398": {
    "FullySupported": false,
    "Achievements": {
      "70": {
        "CriteriaReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACECRITERIA1",
          "Replacement": "4"
        }
      }
    }
  },
```

### Example: bad luck achievement

The workflow is the same as the good luck achievement. This example adds three Halo MCC achievements: `We're Just Getting Started (900)`, `Winter Urgency (915)`, and `Ice In Your Veins (925)`. The game is already supported, so only the criteria change. Because MCC mixes both achievement types, each achievement replaces the event name and the whole data section.

The `MapId` stays 179 (Winter Contingency). Achievement 900 needs a `MissionScore64` of 12750-14999 and a `TimePlayedMS` above 900000. Achievement 915 needs the same score window and a `TimePlayedMS` under 900000. Achievement 925 needs a `MissionScore64` of 15001-17250.

```json
"900": {
        "EventReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACEEVENT",
          "Replacement": "Microsoft.XboxLive.T1144039928.MissionCompleted"
        },
        "DataReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACEDATA",
          "Replacement": "{\"baseType\":\"Microsoft.XboxLive.InGame\",\"baseData\":{\"name\":\"MissionCompleted\",\"serviceConfigId\":\"77290100-225e-4768-9373-98164430a9f8\",\"titleId\":\"1144039928\",\"userId\":\"REPLACEXUID\",\"properties\":{\"Coop\":0,\"DatePlayedUTC\":REPLACEDATEPLAYED,\"DifficultyId\":1,\"GameCategoryId\":18,\"HaloTitleId\":\"HaloReach\",\"Kills\":REPLACEKILLS,\"MapId\":REPLACEMAPID,\"MissionScore64\":REPLACEMISSIONSCORE,\"NumPlayers\":1,\"Penalties\":0,\"PlayerSectionStats\":\"{\\\\\\\"scores\\\\\\\":[0.0,1.0,2.0,3.0,4.0],\\\\\\\"interpolatedScores\\\\\\\":[0.0,1.0,2.0,3.0,4.0],\\\\\\\"times\\\\\\\":[0,1,2,3,4],\\\\\\\"sectionIDs\\\\\\\":[1,2,3,4,5],\\\\\\\"deaths\\\\\\\":0,\\\\\\\"numPlayers\\\\\\\":1,\\\\\\\"skullMask\\\\\\\":0,\\\\\\\"skullCount\\\\\\\":0}\",\"SkullUsedFlags\":0,\"TimePlayedMS\":REPLACETIMEPLAYED,\"TotalCoopMissionsComplete\":0,\"TotalSoloMissionsComplete\":1},\"measurements\":{\"Multiplier\":REPLACEMULTIPLIER,\"SkullMultiplier\":1}}}"
        },
        "Replacement1": {
          "ReplacementType": "Replace",
          "Target": "REPLACEMAPID",
          "Replacement": 179
        },
        "Replacement2": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEKILLS",
          "Min": 200,
          "Max": 300
        },
        "Replacement3": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEMISSIONSCORE",
          "Min": 12750,
          "Max": 14999
        },
        "Replacement4": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACETIMEPLAYED",
          "Min": 900001,
          "Max": 1035000
        },
        "Replacement5": {
          "ReplacementType": "RangeFloat",
          "Target": "REPLACEMULTIPLIER",
          "Min": 1,
          "Max": 2
        },
        "Replacement6": {
          "ReplacementType": "StupidFuckingLDAPTimestamp",
          "Target": "REPLACEDATEPLAYED"
        }
      },
      "915": {
        "EventReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACEEVENT",
          "Replacement": "Microsoft.XboxLive.T1144039928.MissionCompleted"
        },
        "DataReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACEDATA",
          "Replacement": "{\"baseType\":\"Microsoft.XboxLive.InGame\",\"baseData\":{\"name\":\"MissionCompleted\",\"serviceConfigId\":\"77290100-225e-4768-9373-98164430a9f8\",\"titleId\":\"1144039928\",\"userId\":\"REPLACEXUID\",\"properties\":{\"Coop\":0,\"DatePlayedUTC\":REPLACEDATEPLAYED,\"DifficultyId\":1,\"GameCategoryId\":18,\"HaloTitleId\":\"HaloReach\",\"Kills\":REPLACEKILLS,\"MapId\":REPLACEMAPID,\"MissionScore64\":REPLACEMISSIONSCORE,\"NumPlayers\":1,\"Penalties\":0,\"PlayerSectionStats\":\"{\\\\\\\"scores\\\\\\\":[0.0,1.0,2.0,3.0,4.0],\\\\\\\"interpolatedScores\\\\\\\":[0.0,1.0,2.0,3.0,4.0],\\\\\\\"times\\\\\\\":[0,1,2,3,4],\\\\\\\"sectionIDs\\\\\\\":[1,2,3,4,5],\\\\\\\"deaths\\\\\\\":0,\\\\\\\"numPlayers\\\\\\\":1,\\\\\\\"skullMask\\\\\\\":0,\\\\\\\"skullCount\\\\\\\":0}\",\"SkullUsedFlags\":0,\"TimePlayedMS\":REPLACETIMEPLAYED,\"TotalCoopMissionsComplete\":0,\"TotalSoloMissionsComplete\":1},\"measurements\":{\"Multiplier\":REPLACEMULTIPLIER,\"SkullMultiplier\":1}}}"
        },
        "Replacement1": {
          "ReplacementType": "Replace",
          "Target": "REPLACEMAPID",
          "Replacement": 179
        },
        "Replacement2": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEKILLS",
          "Min": 200,
          "Max": 300
        },
        "Replacement3": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEMISSIONSCORE",
          "Min": 12750,
          "Max": 14999
        },
        "Replacement4": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACETIMEPLAYED",
          "Min": 765000,
          "Max": 899999
        },
        "Replacement5": {
          "ReplacementType": "RangeFloat",
          "Target": "REPLACEMULTIPLIER",
          "Min": 1,
          "Max": 2
        },
        "Replacement6": {
          "ReplacementType": "StupidFuckingLDAPTimestamp",
          "Target": "REPLACEDATEPLAYED"
        }
      },
      "925": {
        "EventReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACEEVENT",
          "Replacement": "Microsoft.XboxLive.T1144039928.MissionCompleted"
        },
        "DataReplacement": {
          "ReplacementType": "Replace",
          "Target": "REPLACEDATA",
          "Replacement": "{\"baseType\":\"Microsoft.XboxLive.InGame\",\"baseData\":{\"name\":\"MissionCompleted\",\"serviceConfigId\":\"77290100-225e-4768-9373-98164430a9f8\",\"titleId\":\"1144039928\",\"userId\":\"REPLACEXUID\",\"properties\":{\"Coop\":0,\"DatePlayedUTC\":REPLACEDATEPLAYED,\"DifficultyId\":1,\"GameCategoryId\":18,\"HaloTitleId\":\"HaloReach\",\"Kills\":REPLACEKILLS,\"MapId\":REPLACEMAPID,\"MissionScore64\":REPLACEMISSIONSCORE,\"NumPlayers\":1,\"Penalties\":0,\"PlayerSectionStats\":\"{\\\\\\\"scores\\\\\\\":[0.0,1.0,2.0,3.0,4.0],\\\\\\\"interpolatedScores\\\\\\\":[0.0,1.0,2.0,3.0,4.0],\\\\\\\"times\\\\\\\":[0,1,2,3,4],\\\\\\\"sectionIDs\\\\\\\":[1,2,3,4,5],\\\\\\\"deaths\\\\\\\":0,\\\\\\\"numPlayers\\\\\\\":1,\\\\\\\"skullMask\\\\\\\":0,\\\\\\\"skullCount\\\\\\\":0}\",\"SkullUsedFlags\":0,\"TimePlayedMS\":REPLACETIMEPLAYED,\"TotalCoopMissionsComplete\":0,\"TotalSoloMissionsComplete\":1},\"measurements\":{\"Multiplier\":REPLACEMULTIPLIER,\"SkullMultiplier\":1}}}"
        },
        "Replacement1": {
          "ReplacementType": "Replace",
          "Target": "REPLACEMAPID",
          "Replacement": 179
        },
        "Replacement2": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEKILLS",
          "Min": 200,
          "Max": 300
        },
        "Replacement3": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACEMISSIONSCORE",
          "Min": 15001,
          "Max": 17250
        },
        "Replacement4": {
          "ReplacementType": "RangeInt",
          "Target": "REPLACETIMEPLAYED",
          "Min": 900001,
          "Max": 1035000
        },
        "Replacement5": {
          "ReplacementType": "RangeFloat",
          "Target": "REPLACEMULTIPLIER",
          "Min": 1,
          "Max": 2
        },
        "Replacement6": {
          "ReplacementType": "StupidFuckingLDAPTimestamp",
          "Target": "REPLACEDATEPLAYED"
        }
      }
    }
```

### Stats editor

Under construction.
