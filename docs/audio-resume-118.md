# Linux audio startup after Resume

The long initial silence reproduced on an ordinary start of the published
v1.17.0 binary and on both start and Resume of the candidate. The longest
wait was between the PulseAudio stream becoming ready and the first readable
PCM buffer. No new lifecycle defect was demonstrated. Keep the existing
timeline alignment and silence insertion.

## Experiment

Used the [private Xvfb lab](final-verification-118.md#virtual-linux-capture)
with FFmpeg 6.1.1, x11grab, libx264, RAM storage and the PulseAudio monitor
fallback. Each test ran in a fresh namespace. A single stereo 48 kHz, 440 Hz
tone began 3.9 or 4.8 seconds before startup and continued through every
pause. The playback process stayed alive while both recorder children exited.
Only the private D-Bus menu received Resume. Each save requested more history
than was present, retaining the first video keyframe.

Compared two playback clients. With the original FFmpeg generator the null
sink reported 1,960 ms configured latency before capture. The control used
pacat with 80 ms requested latency and 20 ms process time. The sink then
reported 20 ms. The recorder and its FFmpeg arguments were unchanged. Some
PulseAudio logs reported fallback to socket copying for shared memory blocks.
These measurements describe this virtual server and scheduling environment.

The published Linux executable had SHA-256
`b6e730c8c171a9375338d7f1835da72985efd435c34befeec1839ae6f03897c6`.
The candidate was the same `66983c3d…` Native AOT binary as in the earlier runs.
A temporary observer built through BuildMgr timestamped library calls in
the two private FFmpeg children only. Linux monotonic time zero for each
row was immediately before launching Clippy or sending the Resume event.
Video readiness means x11grab input open, then the first demuxed picture.
Encoded times are the first successful packet returns from libavcodec.
Pulse readiness is the first observed PA_STREAM_READY. PCM is the first
nonempty pa_stream_peek buffer.

## Results

Ranges in milliseconds from the request, rounded to the nearest millisecond.
The last two columns instead use MP4 time zero, the first retained video
keyframe. Padding ends at the first captured AAC packet. Onset is the first
decoded sample above 200 absolute signed 16-bit units, using each packet's
PTS and the sample offset inside that packet.

| Player | Event | N | Video open | Picture | H.264 | Pulse ready | PCM | AAC | Padding | Onset |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| FFmpeg | v1.17 start | 2 | 162–262 | 514–615 | 529–637 | 889–931 | 1518–2656 | 1581–2724 | 798–1907 | 820–1928 |
| FFmpeg | Candidate start | 2 | 157–639 | 509–992 | 527–1017 | 868–1343 | 1648–2606 | 1714–2713 | 495–1940 | 516–1961 |
| FFmpeg | Resume | 5 | 58–84 | 409–435 | 419–447 | 769–801 | 951–2231 | 1058–2291 | 350–1583 | 371–1604 |
| pacat | v1.17 start | 1 | 122 | 474 | 486 | 861 | 876 | 962 | 203 | 224 |
| pacat | Candidate start | 1 | 125 | 476 | 488 | 837 | 844 | 930 | 176 | 197 |
| pacat | Resume | 3 | 65–85 | 416–437 | 425–448 | 768–809 | 786–827 | 871–911 | 163–202 | 184–224 |

For example, the Resume sent at monotonic 252.015416600 s opened video
at +74 ms, returned its first picture at +425 ms and encoded it at +438 ms.
Pulse was ready at +801 ms. The first PCM arrived at +2,231 ms, already
audible. FFmpeg submitted samples at +2,285 ms and emitted AAC at +2,291 ms.
The MP4 contained 75 leading silent packets spanning 1,581 ms. The decoded
tone began at 1,602 ms.

* Both versions start video before audio. LinuxVideoPipeline waits 700 ms
  for early x11grab failure before starting its drain. Video can already
  have encoded pictures waiting in the pipe. LinuxAudioClock anchors the
  first AAC packet on arrival. Subtracting the encoder return times alone
  would therefore overstate the exported gap.
* Opening the audio input to stream readiness took 1.7–3.9 ms. During
  Resume the next wait to PCM was 155–1,430 ms with the original player
  and 17–18 ms with pacat. Every first PCM buffer contained signal within
  its first three stereo samples. Across all cases PCM to first AAC took
  60–107 ms including demuxing, buffering and encoding.
* All 14 MP4s decoded fully. Each started on a video keyframe, had strictly
  increasing PTS and DTS, contiguous AAC packet times and a verified 440 Hz
  tone. Padding matched the recorded first audio minus video timestamps
  within 1.01 ms, including the shortened last padding packet. Tone onset
  followed the first captured AAC PTS by 21.21–21.37 ms, about one AAC frame.
  Maximum absolute track end difference was 40.14 ms.

Removing padding would move sound earlier without recovering missing input.
These short samples establish the cause of the variable delay in this lab.
They cannot measure acoustic latency or frame-exact sync from a constant tone,
or predict behavior of native PipeWire, hardware audio devices or WASAPI.
The private event logs, analysis scripts and per-clip hashes are under
`artifacts/isolated/audio-resume/` and are excluded from Git.

## Regression coverage

Repeated the continuous FFmpeg tone case without the observer on the same
Linux AOT binary. The harness supplied `ram`, which falls back to the default
`ram_only`. All four clips decoded with a 440 Hz tone, a leading keyframe,
increasing PTS/DTS and contiguous AAC timestamps. Times are milliseconds
from the first retained picture.

| Event | First captured AAC | First audible sample |
|---|---:|---:|
| Startup | 538.460 | 559.773 |
| Resume 1 | 1593.632 | 1614.965 |
| Resume 2 | 1189.030 | 1210.342 |
| Resume 3 | 717.969 | 739.282 |

The largest track end difference was 29.438 ms. The padding again matched
the logged arrival gap within 1 ms. The source of the wait was measured in
the earlier instrumented runs. This repeat measures the file and recorder log.

`--test-linux` now drives the recorder's replay transitions with synthetic
packets. It checks the muxed AAC payloads and timestamps after identical
800 ms delays on startup and Resume, a 1.984122 s delay and no delay.
The test includes two frames arriving together and a final 122 µs padding
packet. It needs no sound server or display for this check.
