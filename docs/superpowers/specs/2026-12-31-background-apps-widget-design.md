# Background apps in the floating widget

**Why:** Apps such as WhatsApp keep running after their window is closed. The owner wants to see them and end them with one click, to free RAM and to make "closed" mean closed.

**Goals:** a count on the widget, a list with RAM use, a close button per app, "close all", and a way to hide an app from the list.

Local development servers left running are listed too, so forgotten ones are noticed.

**Non-goals:** automatic closing, blocking restarts, listing every windowless process. Windows may restart WhatsApp for a push notification; it is then listed again.

## Rules

- An app is listed only if it once showed a window and has had none for 10 seconds. Seen apps are remembered in `config.json`, so a hidden restart is caught.
- Minimized windows and windows on another virtual desktop count as open.
- An app is its topmost process whose folder contains the child's folder (`steam.exe` owns `steamwebhelper.exe`). Closing ends its whole process tree.
- Never listed: anything in the Windows folder, protected processes, script interpreters, an app whose tree contains an open window, a protected process or the guard itself, and an app started by another app that has a window open.
- Closing scans again first. If a window has opened since, nothing is ended.
- Scanning runs off the UI thread, and only while the widget is visible. It must never delay thermal protection.

## Local servers

- Listed in their own section as `node :3000`: script and server runtimes (`node`, `python`, `dotnet` and similar) in the user's session that listen on a TCP port. The tooltip shows the command line, to tell projects apart.
- They never have a window, so the seen-window rule does not apply to them.
- The close button ends the listening process and its children. "Close all" leaves servers alone, because one may still be in use.
- Closing checks that the same process still listens. A server that contains the guard in its tree is never listed.

## Approaches

1. **Apps that once had a window (picked):** matches "I closed it but it is still running" and stays short.
2. Every windowless process: simpler, but fills the list with system and developer processes.
3. A fixed list of known apps: misses anything newly installed.
