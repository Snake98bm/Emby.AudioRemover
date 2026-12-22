# AudioRemover 1.2.0

Fixes from the weekly code review. Same settings, history and backups.

**New setting:** "Keep this much free space (GB)" on the Backups tab, 100 by default, the same as in SubTools. A video is only changed when that much stays free. Set 0 for the old behaviour.

## Safer rewrites

- ffmpeg now stops with a failure on any read error, so a share that drops for a moment can no longer leave a shorter new file behind. The new file's picture and sound are checked right up to its end.
- Dolby Vision in MP4, M4V and MOV files is kept, and the check after the rewrite makes sure of it.
- MKV cover pictures stay cover pictures, MP4 chapter and timecode tracks no longer pile up, Blu-ray `.m2ts` files keep their format, and TV recordings with unusual data streams can be rewritten. Every track of the new file is compared with the original.
- An MP4 that starts playing quickly over the network (index at the front) keeps doing so.
- A rewrite, probe or listening step that hangs is stopped after a while and counted as failed, so it no longer holds the whole run.

## Backups

- When SubTools changes a video after AudioRemover did, the first backup stays the true original. A new copy of the video still gets a backup of its own.
- With a backup folder, AudioRemover now keeps its backups in an `AudioRemover` folder inside it, so it can share the backup folder with SubTools. Backups already in the folder are still found and restored.
- A backup folder that is inside a library (or holds one) is refused with a clear message, and backup copies are never treated as videos.
- If the backup folder's share isn't mounted, the run stops with a clear message instead of writing backups to the system disk.
- Videos whose folder was renamed or moved keep their backups: the restore, the clean-up list and the age rule all follow them. A backup that can't be found is skipped and stays on the list.
- The age rule counts from the last change a backup undoes, and never deletes a backup whose video is missing.
- A restore that fails half-way (the video is in use) leaves the video in place.
- The record of what was done is kept with a second copy, used if the main file is damaged by a power cut.

## Status and waiting

- The status line now shows videos skipped after failures and videos left for a later run, instead of counting them as "already fine". The skipped ones are listed under it with their last error.
- When the media share can't be reached, the status says so plainly.
- After SubTools is removed, AudioRemover no longer follows the settings it left behind.
- A video SubTools hasn't checked after 14 days (test mode, or a library it doesn't cover) is done without waiting for it.

## Other fixes

- Track titles some programs store in the "handler name" are read too.
- On Linux, when a file's owner can't be kept, its group still is where possible, and a warning says when it isn't.
- New videos that arrive while another AudioRemover task is running get their own run afterwards.
