# AudioRemover 1.3.1

Settings, history and backups are kept.

## Safer when something goes wrong

- When the share goes away at the very moment a changed video is put in place, its original is put back by itself as soon as the share answers again.
- The settings file survives a power cut or a full disk: the save before it is kept and used when the file is damaged, and the settings page says so. Settings that can't be read are never replaced by those of a new install, and no run starts with them. The suggested text is kept the same way.
- "Clean up old backup files" no longer ticks a backup that may be the only copy: one whose video is missing, or one that looks like the moved backup of a video on the restore list. They are listed, and you can still tick them.

## Fixes

- Listening to a track no longer hangs a run when the file or its share stops answering.
- "Add to the list" adds what is in the Suggested text box, also lines typed just before the click.
- "Re-check every video" stays off after a run has acted on it, also when the settings page was open the whole time. Settings saved while a run is going stay.
- Text to remove: a tag in brackets with a comma, like [Group, 1080p], is one entry. A comma left over at the end of a cleaned name goes too.
- The list of changed videos works on servers whose language writes the time with dots.
- Log links only work for a signed-in admin.
