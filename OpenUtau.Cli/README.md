# openutau-cli

A command line front end to the same project tools the in-app AI assistant uses, so an
external agent (an IDE assistant, a script, another chat window) can read and edit a `.ustx`
project the way the built-in assistant does.

```
dotnet run --project OpenUtau.Cli -- tools
```

## Commands

| Command | What it does |
| --- | --- |
| `tools` | Print the tool definitions with JSON Schema arguments. Feed this to a model. |
| `info <project.ustx>` | Tempo, tracks and parts, with note counts. |
| `notes <project.ustx> --part 0 [--offset 0] [--limit 200]` | Notes with start time, duration, pitch and lyric. |
| `set-lyrics <project.ustx> --part 0 --start 0 --lyrics "la,li,lu" [--out file]` | Write lyrics onto consecutive notes. |
| `apply-lyrics <project.ustx> --part 0 --file song.lrc [--out file]` | Parse LRC, SRT or plain text and write it onto the notes. |
| `serve <project.ustx>` | Long lived mode: one JSON request per line on stdin, one JSON answer per line on stdout. |

All output is JSON except the `serve` progress note on stderr. Exit codes: `0` success,
`1` bad arguments or tool error, `2` the project could not be read.

`--out` writes to a different file; without it the project is saved in place after a change.

## Line protocol

`serve` keeps the project loaded, so an agent does not pay process start up per call:

```
$ dotnet run --project OpenUtau.Cli -- serve song.ustx
{"tool":"get_project_info","arguments":{}}
{"ok":true,"result":"{...}","changed":false}
{"tool":"set_lyrics","arguments":{"part":0,"start":0,"lyrics":["la","li"]}}
{"ok":true,"result":"Wrote 2 lyrics on part 0.","changed":true}
```

Requests: `{"tool": "<name from `tools`>", "arguments": {...}}`. Answers: `ok`, `result`
(the same text the in-app assistant receives), `changed` when the project was written back,
or `error`. A blank line ends the session. The project is reloaded per `serve` start only, so
finish edits before the app reopens the file.

## Notes

- Changes from the CLI are saved directly; the in-app assistant routes the same tools through
  the undo stack instead.
- The tools do not touch audio or rendering, only project data: parts, notes, lyrics.
- Text encoding is UTF-8 for both the project and lyric files.
