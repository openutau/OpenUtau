# openutau-cli

A command line front end to the same project tools the in-app AI assistant uses, so an
external agent (an IDE assistant, a script, another chat window) can read and edit a `.ustx`
project the way the built-in assistant does — plus a few things the app only offers by hand:
creating a project, running a script of edits in one save, importing lyrics into every part,
dry running, and exporting LRC/SRT for the whole project.

```
dotnet run --project OpenUtau.Cli -- tools
```

## Commands

| Command | What it does |
| --- | --- |
| `new <project.ustx> [--bpm 120] [--name "Song"]` | Write an empty project. |
| `tools` | Print the tool definitions with JSON Schema arguments. Feed this to a model. |
| `capabilities <project.ustx>` | The tool list as this host reports it, plus whether undo/save exist. |
| `info <project.ustx>` | Tempo, key, tracks and parts, with note counts. |
| `tracks <project.ustx>` | Player settings: singer, phonemizer, mute, solo, volume, pan. |
| `parts <project.ustx> [--track 0]` | Parts with track, start, duration and note counts. |
| `notes <project.ustx> --part 0 [--offset 0] [--limit 200]` | Notes with tick, time, duration, pitch, lyric and id. |
| `tempo <project.ustx>` | Tempo and time signature changes, in ticks and milliseconds. |
| `search <project.ustx> [--query la] [--pitch C4] [--part 0] [--limit 50]` | Find notes by lyric and pitch. |
| `export-lyrics <project.ustx> [--format lrc\|srt] [--part 0] [--out song.lrc]` | Lyrics as LRC or SRT, one part or the whole project. |
| `set-lyrics <project.ustx> --part 0 --start 0 --lyrics "la,li,lu"` | Write lyrics onto consecutive notes. |
| `apply-lyrics <project.ustx> --part 0 --file song.lrc` | Parse LRC, SRT or plain text and write it onto a part's notes. |
| `import-lyrics <project.ustx> --file song.txt` | Fill every part in order; timed text keeps its timings. |
| `call <project.ustx> --tool add_note --args '{"part":0,"pitch":"C4","startMs":0,"durationMs":500}'` | Any tool, one call. |
| `batch <project.ustx> --file script.json` | Many calls, one save. Reads stdin when `--file` is omitted. |
| `stats <project.ustx>` | Counts only, for shell scripts. |
| `serve <project.ustx>` | Long lived mode: one JSON request per line on stdin, one answer per line on stdout. |

All output is JSON except the `serve` progress note on stderr. Exit codes: `0` success,
`1` bad arguments or tool error, `2` the project could not be read.

`--out` writes to a different file; without it the project is saved in place after a change.
`--dry-run` applies everything in memory and never writes; it works for `call`, `batch` and
`serve`. `batch --continue-on-error` keeps going after a failed item and reports each result,
but then does not save, so a partly failed script cannot leave a half-edited project behind.

## Batch script

```json
[
  {"tool": "add_track", "arguments": {"name": "Lead"}},
  {"tool": "add_part", "arguments": {"track": 0, "startMs": 0, "durationMs": 4000}},
  {"tool": "add_notes", "arguments": {"part": 0, "notes": [
    {"startMs": 0, "durationMs": 500, "pitch": "C4", "lyric": "la"},
    {"startMs": 500, "durationMs": 500, "pitch": "D4", "lyric": "li"}]}},
  {"tool": "set_tempo", "arguments": {"bpm": 96.0}},
  {"tool": "export_lyrics", "arguments": {"format": "lrc"}}
]
```

An object with a `calls` array is also accepted, which leaves room for script metadata later.

## Tool set

Reading: `get_capabilities`, `get_project_info`, `get_tracks`, `get_parts`, `get_notes`,
`get_tempo_map`, `search_notes`, `export_lyrics`.

Notes: `add_note`, `add_notes`, `delete_notes`, `move_notes`, `resize_notes`,
`set_note_pitch`, `set_lyrics`, `apply_timed_lyrics`.

Parts: `add_part`, `delete_part`, `move_part`, `resize_part`, `rename_part`, `duplicate_part`.

Tracks and project: `add_track`, `delete_track`, `move_track`, `rename_track`, `set_track`,
`set_tempo`, `set_time_signature`, `set_key`, `save_project`.

`undo`, `redo` and `web_search` appear only where they mean something: the app has a history,
the CLI does not, and search needs a configured endpoint.

Indexes are stable per call: `part` is the index in `parts`/`get_parts`, `track` is the track
number, and `from` counts notes in time order. Times are milliseconds, pitches are names such
as `C4` or `A#3`, and `get_notes` also returns the raw `tick` when a script prefers ticks.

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
or `error`. A blank line ends the session.

## Notes

- Changes from the CLI are saved directly; the in-app assistant routes the same tools through
  the undo stack instead, one undo step per call.
- The tools do not touch audio or rendering, only project data: tracks, parts, notes, lyrics,
  pitches, tempo, time signature and key.
- Text encoding is UTF-8 for both the project and lyric files.
