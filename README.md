# Datum

Datum is a light Windows viewer for AutoCAD DWG drawings. Open a file, look at model space and the paper layouts, pan and zoom, and turn layers on and off. It reads drawings. It does not edit them.

![Datum showing the sample plate](docs/screenshots/model.png)

The picture above is [samples/plate.dwg](samples/plate.dwg), a small drawing included with the source.

## Screenshots

The model tab. Drag to pan, and use the wheel to zoom. The view stays light while you move, then redraws when you stop.

![Model tab of the sample plate](docs/screenshots/model.png)

Layers. The list follows the drawing. White AutoCAD color 7 is drawn in black so it shows on the page.

![Layer list open over the sample plate](docs/screenshots/layers.png)

Paper space. Each layout is a tab along the bottom. Model is the one that opens first.

![Notes layout of the sample](docs/screenshots/notes.png)

A large file shows a short bar in the top right until the first view is up. After that, the corner stays empty.

## Download

The [latest release](https://github.com/ksagarsee/Datum/releases/latest) has `Datum.exe`. It needs the [.NET 8 runtime](https://dotnet.microsoft.com/download/dotnet/8.0) on the machine. Windows will say so if the runtime is missing.

Open a drawing by passing its path:

```text
Datum.exe "C:\drawings\plan.dwg"
```

Or start Datum and use the folder button.

To make it the default app for `.dwg` files, right-click a drawing, choose **Open with**, then **Choose another app**. Pick `Datum.exe` and check **Always use this app**. Leave the exe where it is. The association points at that path.

## What it draws

- Lines, polylines, arcs, circles, ellipses, and splines
- Solids and hatches
- SHX text when those fonts are installed with AutoCAD, and Arial when a font or glyph is missing
- MText paragraphs (`\P`) and height changes (`\H`)
- Dimensions, leaders, and paper-space balloons
- Lineweights heavier than 0.25 mm. Thinner weights stay hairlines
- Paper-space viewports, including the layers frozen in each viewport

Fit uses the body of the drawing. A stray line far from the part does not become the whole view.

## What it does not do

- Edit, save, or plot
- 3D views, solids as shaded models, or orbit
- Point modes 0 and 1. Those are a one-pixel dot, or nothing. Datum skips them so they do not turn into crosses
- A separate table grid. Lines and text that already make up a table still show

## Build

You need the .NET 8 SDK.

```text
dotnet build DwgView.slnx -c Release
dotnet run --project src/DwgView.App -c Release -- samples/plate.dwg
```

A headless check writes a 1400 by 900 PNG and does not open a window:

```text
dotnet run --project src/DwgView.App -c Release -- --snapshot samples/plate.dwg out.png fit
dotnet run --project src/DwgView.App -c Release -- --snapshot samples/plate.dwg out.png page:Notes
```

Publish a single exe for this PC. The published file is named `DwgView.exe` because that is the assembly name. Rename it to `Datum.exe` if you want the name Windows shows.

```text
dotnet publish src/DwgView.App/DwgView.App.csproj -c Release -r win-x64 --self-contained false -o dist -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

## How the code is split

`DwgView.Core` reads the DWG with [ACadSharp](https://github.com/DomCR/ACadSharp) and flattens it. Model space becomes segments, labels, and filled patches. Each paper layout becomes a page with its own geometry and viewports. Public types in that project describe the scene. The comments on the less obvious rules (fit, splines, point marks, mirrored balloons, SHX codes) sit next to the code that implements them.

`DwgView.App` is the Avalonia window. `DwgCanvas` owns pan, zoom, and the progress signal. `WorldDraw` paints with Skia and keeps a grid over the segments so a zoomed view does not walk the whole file.

The project folder, the assembly, and the namespaces stay `DwgView`. The window title, the icon, and `Datum.exe` are Datum.

SHX fonts are picked up from each Autodesk product's `Fonts` folder under Program Files, and from the per-user Support folders under `%AppData%\Autodesk`.

## License

No license is included. All rights reserved.
