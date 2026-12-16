NYXORA
Beyond the sound, into the feeling.
=======================================
A real Windows music player. Made by Bardiya.

Start it
--------
Double-click  NYXORA.exe   (or start.bat).

It is a normal Windows window. No browser tab, no address bar, no internet needed.
The tiny web server runs inside the app on 127.0.0.1 and picks a free port by itself,
so the old "port already in use" problem is gone.

What you can do
---------------
- Add songs with "Add songs" (drag and drop works too). MP3, M4A, FLAC, OGG, WAV.
- Search your library, mark favourites, edit title / artist / album.
- Play, pause, seek, shuffle, repeat, volume. Live spectrum bars follow the beat
  and pick up the colours of the current cover art.
- Theater view: a full-screen "now playing" stage with big art, spinning vinyl,
  mirrored visualizer, seek / volume and the up-next queue.
- A quiet dark studio look with a bundled Vazirmatn font for Persian titles,
  a brand-new app icon and a matching logo in the sidebar.
- Delete a song, or open the songs folder.
- Find music: search SoundCloud inside the app and press Add, or paste a
  SoundCloud track link / direct audio link to download it into your library.

Native window features
----------------------
- Custom title bar: pin on top (always on top), mini player, minus, square,
  fullscreen, close.
- Fullscreen (F11 or the fullscreen button): the window covers the whole monitor
  and remembers that state next time.
- Minimize and the app turns into a small player in the corner of the screen,
  with cover art, title, progress and prev / play / next.
- Tray icon menu: show, mini player, theater view, fullscreen, play / pause,
  next, previous, open songs folder, exit.
- Window size, position, pin, fullscreen and mini mode are remembered next time.
- Only one copy runs at a time. Launching again just brings the window back.
- Rounded corners on Windows 11, flat graphite panels, dark theme.

Keyboard
--------
Space      play / pause
N / P      next / previous track
S / R      shuffle / repeat
F          favourite
M          mute
Left/Right seek 5 seconds
/          search
T          theater view on / off
F11        fullscreen on / off
Ctrl+M     mini player on / off
Esc        leave theater / fullscreen, close dialogs
?          show the shortcut list

Where everything lives
----------------------
media\            the audio files (renamed to safe ids, keep the folder intact)
data\library.json titles, artists, favourites, embedded cover art
desktop\src\      C# source of the app (WinForms + WebView2)
app\index.html    the interface
app\vazirmatn.woff2  bundled Persian / Latin UI font (Vazirmatn, OFL licence)
app\nyxora-serif.woff2  italic display font for the slogan (Cormorant Garamond, OFL)
app\favicon.png   small logo used by the browser tab
app.ico           multi-size app icon (16 - 256 px)

Window state and WebView cache: %LOCALAPPDATA%\NYXORA\
Nothing is uploaded anywhere. Your files never leave this PC.

Optional: the old browser mode
------------------------------
open-in-browser.bat still starts server.ps1 and opens the same interface in a browser.
The interface hides the window buttons when it is not running inside the app.

Believe in yourself :)
