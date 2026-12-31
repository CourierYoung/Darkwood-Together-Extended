# Darkwood Together Extended

[**Download Setup for Windows x64 (2.3.15)**](https://github.com/CourierYoung/Darkwood-Together-Extended/releases/download/v2.3.15/Darkwood-Together-2.3.15-Setup.exe) · [All releases](https://github.com/CourierYoung/Darkwood-Together-Extended/releases)

An unofficial multiplayer mod for the Steam version of Darkwood 1.4.2. Host a game over LAN or invite friends through Steam.

## Install and play

1. Close Darkwood. Run `Darkwood-Together-2.3.15-Setup.exe` on each player's PC. Setup includes BepInEx and both languages.
2. Check the detected game folder or browse to the folder containing `Darkwood.exe`. Select **Install and verify**.
3. Launch the game and select **Multiplayer**. One player hosts the room and the others join.

Use the same installer for everyone, even if you previously tested a build labeled 2.3.15. Different builds can fail the connection check.

**Voice chat** is active while playing with others. Leave the room to stop sharing microphone audio.

## Languages

**Supports English and Chinese.** Setup uses Chinese when the Windows display language is Chinese and English otherwise. In-game menus and prompts follow Darkwood's own language setting. Select Chinese in the game settings to play in Chinese.

The installer includes both translation packs. The source tree is English only. To build with Chinese support, place `zh-CN.json` (game) and `Setup.zh-CN.tsv` (installer) in `assets/Localization/` before running the build script.
