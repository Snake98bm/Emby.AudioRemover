# AudioRemover 1.3.0

## Count boxes at the top of the page

Movies changed, TV episodes changed, audio tracks removed, videos checked and left to check. Click a box to see the list behind its number, and search it.

## Fixes

- New videos that are waiting for their run are kept when Emby restarts. Before, they waited for the next full run.
- If Emby stops hard while a video is being changed, its backup is now always on the restore list, and a half-copied backup is cleaned up.
- A video that SubTools or MediaHealth changed is recognized even when their backup of it is gone, so AudioRemover's own backup stays the original.
- A backup folder inside any Emby library is refused, also when that library isn't ticked here.
- A video that was moved or renamed keeps its original hash, so subtitle sites still recognize it.
- Hash-matched subtitles: titles with accents, other spellings of a number, or a different original title no longer count as another film.
- A folder or episode that MediaHealth renames keeps its AudioRemover backup and records.
- Read-only backups can be deleted by the clean-up.
- The status lines of the update, Whisper and "Find text to remove" keep updating after the page is opened again.
