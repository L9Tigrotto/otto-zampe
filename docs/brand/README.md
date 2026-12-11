# Brand

`icon.svg` is the icon's source: a spider on its web, with an envelope for a body. `icon.png` (256 px) and `icon@2x.png` (512 px) are rendered from it with Chrome. Run from the repo root (`| Out-Null` makes PowerShell wait for Chrome):

```powershell
$chrome = 'C:\Program Files\Google\Chrome\Application\chrome.exe'
$svg = "file:///$((Resolve-Path docs\brand\icon.svg) -replace '\\', '/')"
& $chrome --headless=new --hide-scrollbars --window-size=512,512 --default-background-color=00000000 --screenshot="$PWD\docs\brand\icon@2x.png" $svg | Out-Null
& $chrome --headless=new --hide-scrollbars --window-size=512,512 --default-background-color=00000000 --force-device-scale-factor=0.5 --screenshot="$PWD\docs\brand\icon.png" $svg | Out-Null
```

Keep the window at 512 px and scale down for the 256 px file: a headless window narrower than about 500 px lays the page out wider and cuts the icon.

`docs/social-preview.html` makes the repository's social preview (GitHub Settings, Social preview) the same way, at 1280 x 640:

```powershell
& $chrome --headless=new --hide-scrollbars --window-size=1280,640 --screenshot="$PWD\docs\social-preview.png" "file:///$((Resolve-Path docs\social-preview.html) -replace '\\', '/')" | Out-Null
```
