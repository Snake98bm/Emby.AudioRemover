# AudioRemover 1.2.2

## A run no longer logs an error for every video when the media share goes away

When the share dropped out during a run (a NAS or router restarting, for example), every video left in the run failed with the same long error, and the log grew by megabytes.

AudioRemover now notices that the library folder can't be reached any more. It writes one line and leaves the rest of that share's videos for the next run. Libraries on other drives or shares go on as usual, and the status on the settings page says the run stopped early and why.

A rewrite that was cut off by the share going away no longer counts as a failure of that video.
