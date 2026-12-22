# AudioRemover 1.2.1

One fix. Same settings, history and backups.

## A video fixed by MediaHealth keeps its true original

When MediaHealth fixed a video that AudioRemover had already changed, AudioRemover took it for a new download. The true original was then set aside as "an earlier file's backup", and a restore no longer brought it back.

AudioRemover now reads MediaHealth's own record of what it changed, next to the one of SubTools. The first backup stays the true original, also when more than one plugin changed the video in between. A real new copy of a video still gets a backup of its own.
