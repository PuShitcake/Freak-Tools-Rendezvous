# Freak Tools Rendezvous

I was too lazy to write the download section and do the rest by hand, so I made this tool for myself and archived it here.

- **QC Model Maker** builds TF2 player models for all nine classes with the cosmetics you select. It decompiles the source models, writes the QC with material paths and Uber skins, and compiles the `.mdl` and its companion files.
- **CFG Model Maker** turns selected TF2 cosmetics into copy-ready `wearable` blocks for a boss config.
- **CFG Download Writer** generates copy-ready download entries for materials, `.mdl` models, and `.mp3` or `.wav` sounds.

## Screenshots

### QC Model Maker

![QC Model Maker showing a selected Tin Pot style on Soldier and a completed build](docs/images/qc-model-maker.png)

### CFG Model Maker

![CFG Model Maker showing three selected Scout cosmetics and the generated wearable blocks](docs/images/cfg-model-maker.png)

### CFG Download Writer

![CFG Download Writer showing selected material, model, and sound files with the generated download entries](docs/images/downloader-writer.png)

## Credits

QC Model Maker uses Crowbar Command Line 0.74 for decompilation. ZeqMacaw created Crowbar, Fay (UltraTechX) adapted it for the command line, and Fer3D published the 0.74 update. [Crowbar CLI 0.74 release](https://github.com/Fer3D/Crowbar-Command-Line-UPDATED/releases/tag/0.74)

Crowbar Command Line is licensed under CC BY-SA 3.0. [Release license](https://github.com/Fer3D/Crowbar-Command-Line-UPDATED/blob/0.74/License) · [Included license notice](tools/Crowbar-License.txt)

> [!NOTE]
> If Crowbar CLI is missing from the tools folder, the app downloads it automatically the first time you build a model.
