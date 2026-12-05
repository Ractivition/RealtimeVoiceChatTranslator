# ROB RUN Translator

ROB RUN (Steam / Windows 11) game voice-chat English-to-Japanese subtitle overlay.

## Current status

- [x] WPF application foundation
- [x] Always-on-top transparent subtitle overlay
- [x] GitHub Actions Windows build
- [ ] ROB RUN process audio capture
- [ ] GPU speech recognition (faster-whisper)
- [ ] Japanese translation
- [ ] Installer / portable release package

## Build

The GitHub Actions workflow builds a self-contained Windows x64 application.
Open the **Actions** tab, select **Build Windows app**, and download the
`RobRunTranslator-win-x64` artifact after the workflow completes.

## Requirements

- Windows 11 x64
- NVIDIA GPU recommended for the planned local speech-recognition backend
