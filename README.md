Star Trek Elite Force II -- Asset Viewer
========================================

A viewer for the models, animations, and textures in Star Trek Elite Force II. Requires the game to be installed.

<img src="./img/screenshot_models.PNG" alt="Models tab showing Munro mid-walk" width="48%"> <img src="./img/screenshot_textures.PNG" alt="Textures tab showing the texture library" width="48%">

## Status

Mostly works. Some models don't have all pieces fully load, the shader system doesn't animate (so glowing masked regions don't glow), and fx are not implemented. But if you just want to see the models and animations, or identify a texture, yeah works great.

## Usage

Run `EliteForce2Viewer.exe`. The viewer looks for a GOG installation automatically. If it doesn't find yours, use **Open game folder…** and select the installation directory or its `base` folder.

Use the **Models** tab to browse characters, props, vehicles, and weapons, and see their animations.

Use the **Textures** tab to browse and filter thumbnails.

## Building

Windows only. Requires the .NET 7 SDK to build and the .NET 7 Desktop Runtime to run.

```powershell
dotnet build --configuration Release
```

The executable will be in `bin\Release\net7.0-windows`.

## AS-IS

This project is provided "as-is". The author won't be taking PR's or responding to issues on github (or elsewhere). It is open source so that other people can benefit from using it, forking it, or just seeing how it works. But it is not a living project.
