# Third-party notices

Darkwood Together includes code from colorfulbird3's Darkwood Multiplayer Framework (https://github.com/colorfulbird3/Darkwood-Multiplayer-framework/tree/5c5cdc63ffed7dad97524aae6586086f11e39902). The [original MIT license](LICENSE.upstream) applies to that code. The [MITNC-1.1 license](LICENSE) covers CourierYoung's additions.

## Windows runtime

The installer uses unmodified files from BepInEx 5.4.23.6 for Windows x64 (https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6). The third-party components retain their own licenses. These notices and license texts are available in Setup under About.

| Component | Source | License |
| --- | --- | --- |
| BepInEx | BepInEx/BepInEx (https://github.com/BepInEx/BepInEx/tree/v5.4.23.6) | [MIT](licenses/BepInEx.txt) |
| HarmonyX | BepInEx/HarmonyX (https://github.com/BepInEx/HarmonyX/tree/v2.9.0) | [MIT](licenses/HarmonyX.txt) |
| Harmony | BepInEx/HarmonyX (https://github.com/BepInEx/HarmonyX/tree/v2.9.0) | [MIT](licenses/Harmony.txt) |
| HarmonyXInterop | BepInEx/BepInEx.Harmony (https://github.com/BepInEx/BepInEx.Harmony/tree/d4cdcb4cdeac14a0b77012165f5f5a9f5032a9fa) | [MIT](licenses/HarmonyXInterop.txt) |
| MonoMod | MonoMod/MonoMod (https://github.com/MonoMod/MonoMod/tree/v22.01.29.01) | [MIT](licenses/MonoMod.txt) |
| Mono.Cecil | jbevain/cecil (https://github.com/jbevain/cecil/tree/0.10.4) | [MIT](licenses/Mono.Cecil.txt) |
| UnityDoorstop | NeighTools/UnityDoorstop (https://github.com/NeighTools/UnityDoorstop/tree/v4.6.0) | [LGPL-2.1](licenses/UnityDoorstop.txt) |

Unity Doorstop is distributed as an unmodified separate library (`winhttp.dll`). Download its corresponding source code and build files (https://github.com/NeighTools/UnityDoorstop/archive/refs/tags/v4.6.0.zip). You can replace this library. The license for the fork's additions does not restrict modification of this library or reverse engineering for debugging those modifications.

Darkwood, Unity and Steamworks binaries are supplied by the player's game installation. The installer includes no game files, 3D assets or personal gameplay plugins. The upstream `libs/` directory is retained for its original build process. The Together build reads its runtime dependencies from the specified BepInEx release.

## Radio

Radio switch sounds: "Walkie Talkie on/off.wav" by cs2975871, Freesound. https://freesound.org/people/cs2975871/sounds/514185/ — CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/). Public preview trimmed, faded and resampled.
