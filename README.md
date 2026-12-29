# D_OpenUtau

**Duarte's OpenUTAU fork**, maintained by [DuduTSN](https://github.com/DuduTSN) for **UniverStars**.

> We are dedicated to creating virtual vocalists and voicebanks for free vocal synthesis software.

This fork is based on [OpenUTAU](https://github.com/stakira/OpenUtau) by stakira and the OpenUTAU contributors. It adds native **LeapSinger** support, a **Singers** gallery, piano roll **customization options** and **WAV + Lab** export. Everything else works as in upstream OpenUTAU.

<!-- Optional screenshot: ![D_OpenUtau](docs/screenshot.png) -->

## Features

### Native LeapSinger support

LeapSinger voicebanks are a singer type of their own (`leapsinger`). They are not loaded as DiffSinger, and DiffSinger code is not changed.

- **Voicebank format.** Put the voicebank in the `Singers` folder:

  ```text
  Singers/
    My LeapSinger Voice/
      character.txt
      character.yaml        (singer_type: leapsinger)
      leapsinger.yaml
      leapsinger/
        acoustic.onnx
        phonemes.json
        speakers.json       (when the model uses spk_embed)
      dsvocoder/
        vocoder.onnx
        vocoder.yaml
  ```

  A voicebank is recognized as LeapSinger by `singer_type: leapsinger` in `character.yaml`, or, if no singer type is set, by a `leapsinger.yaml` file in its folder.
- **LEAP JA phonemizer.** A Japanese phonemizer with a built-in hiragana, katakana and romaji table. The vowel starts on the beat and the consonants are placed before it, with consonant lengths taken from built-in duration tables (for example `ts`, `s`, `sh` and `ch`).
- **NHVSing vocoder.** The renderer runs the vocoder bundled in the voicebank's `dsvocoder` folder. If the vocoder has a `uv` input it is treated as NHVSing; otherwise it is treated like NSF-HiFiGAN. The acoustic model takes `tokens`, `durations` and `f0`, plus the optional `spk_embed`, `exc_noise` and `x0_loggain` inputs.

### Singers tab

The welcome screen has a **Singers** button that opens the **Singer Gallery**. It shows every installed singer as a card with its image and name. Selecting a singer shows a larger image and the text of the voicebank's `readme.txt`, with web links clickable.

<!-- Optional screenshot: ![Singer Gallery](docs/singer-gallery.png) -->

#### Singer images

The gallery shows the image named in the voicebank's configuration files, as a path relative to the voicebank folder:

- `character.txt`: `image=<file>`, for example `image=icon.png`
- `character.yaml`: `image: <file>`, for example `image: icon.png`

If both files name an image, `character.yaml` is used. If the `character.yaml` image is missing or is not a valid image, the `character.txt` image is used instead. Key names are case-insensitive, and extra spaces and quotes around the value are ignored. `character.txt` can be UTF-8 (with or without BOM) or Shift-JIS. This works for classic UTAU, DiffSinger, ENUNU and LeapSinger singers.

### Customization options

In **Tools > Preferences > Appearance**:

- **Piano roll background image:** choose an image (PNG, JPG, BMP or WebP) to draw behind the notes, set its opacity, or clear it.
- **Piano roll tool icons:** the **Open piano roll icons folder** button opens the `PianoRollIcons` folder in OpenUTAU's data folder. To replace a tool icon, put a PNG named after the tool there (for example `penTool.png` or `eraserTool.png`) and reopen the piano roll.


### WAV + Lab export

**File > Export Audio** has two new entries, **Export Wav + Lab Files** and **Export Wav + Lab Files To...**. They export each track as a mono WAV, as the normal WAV export does, and also write an HTK label file (`.lab`) with the same name. The labels use the phonemes produced by the phonemizer, and gaps are filled with rests so the labels match the WAV timeline.

Before exporting, choose the label format:

- **NNSVS:** rests are `sil` at the start and end and `pau` in between; breaths are `br`.
- **DiffSinger:** rests are `SP`; breaths are `AP`.

## Building

Requirements: the [.NET SDK](https://dotnet.microsoft.com/download) version required by the project (.NET 10 or newer).

On Windows, run `Compilar_OpenUTAU.bat` from the repository root. It publishes a self-contained win-x64 build to `D_OpenUtau_Compilado`, a folder next to the repository, and keeps the `Singers`, settings and other user data of the previous build in that folder.

Or build manually:

```sh
dotnet build OpenUtau/OpenUtau.csproj -c Release
dotnet publish OpenUtau/OpenUtau.csproj -c Release -r win-x64 --self-contained true -o publish_win_x64
```

## Credits

- [OpenUTAU](https://github.com/stakira/OpenUtau) by stakira and the OpenUTAU contributors, the base editor this fork is built on.
- [LeapSinger](https://github.com/wavtechyukky/LeapSinger), [NHVSing](https://github.com/wavtechyukky/NHVSing), [VocaTab](https://github.com/wavtechyukky/vocatab) and [PrettyPitch](https://github.com/wavtechyukky/PrettyPitch) by wavtechyukky.
- [pc-NSF-HiFiGAN](https://github.com/openvpi/vocoders) by OpenVPI.
- [ONNX Runtime](https://github.com/microsoft/onnxruntime) by Microsoft.
- LeapSinger integration, LEAP JA phonemizer, Singers tab, customization options and WAV + Lab export: Duarte Alves ([DuduTSN](https://github.com/DuduTSN)), UniverStars.

## License

This project is licensed under the MIT License, like upstream OpenUTAU. See [LICENSE.txt](LICENSE.txt).

```text
The MIT License (MIT)

Copyright (c) 2014 Stakira
```
