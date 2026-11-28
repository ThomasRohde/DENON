# Audio tag fixtures

Half a second of a 440 Hz sine tone, mono, made with FFmpeg 8 (`AudioTagReaderFormatTests` reads them). Keep them tiny.

| File | Command (after `ffmpeg -f lavfi -i sine=frequency=440:sample_rate=8000:duration=0.5 -ac 1`) |
| --- | --- |
| `tiny.ogg` | `-c:a libvorbis -q:a 0` + tags |
| `tiny.opus` | `-c:a libopus -b:a 6k` + tags (pre-skip 312) |
| `tiny.wma` | `-c:a wmav2 -b:a 32k` + tags |
| `tiny.aac` | `-c:a aac -b:a 8k` (raw ADTS, no tags, 5 frames) |
| `tiny.wav` | `duration=0.1`, `-c:a pcm_u8`, title/artist/album/track (LIST INFO) |
| `tiny.mp3` | `sample_rate=22050`, `-c:a libmp3lame -b:a 8k`, title and disc (Info + LAME tag: delay 576, padding 1071) |

Tags: `-metadata title="Tëst Title" -metadata artist="Test Artist" -metadata album="Test Album" -metadata track=3/12 -metadata disc=2/2`.
