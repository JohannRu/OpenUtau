using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Classic;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Headless {
    public static class HeadlessRenderer {
        private static readonly string[] KnownRenderers = new[] {
            Renderers.CLASSIC,
            Renderers.WORLDLINE_R,
            Renderers.WORLDLINE_R2,
            Renderers.ENUNU,
            Renderers.VOGEN,
            Renderers.DIFFSINGER,
            Renderers.VOICEVOX,
        };

        public static async Task RenderOneAsync(
            RenderJob job,
            HeadlessOpenUtauHost host,
            CancellationToken cancellationToken = default) {
            if (job == null) {
                throw new ArgumentNullException(nameof(job));
            }
            var inputPath = RequireInputPath(job.InputPath);
            var outputPath = RequireOutputPath(job.OutputPath);
            EnsureOutputWritable(outputPath);

            var project = Formats.ReadProject(new[] { inputPath });
            if (project == null) {
                throw new HeadlessRenderException($"Failed to load project: {inputPath}");
            }
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            host.ClearErrors();

            ApplyOverrides(project, job);
            project.ValidateFull();
            await DocManager.Inst.PhonemizerRunner.WaitForIdleAsync();
            cancellationToken.ThrowIfCancellationRequested();
            EnsureProjectReady(project);

            if (job.AutoPitch) {
                ApplyAutomaticPitch(project, cancellationToken);
                project.ValidateFull();
                await DocManager.Inst.PhonemizerRunner.WaitForIdleAsync();
                cancellationToken.ThrowIfCancellationRequested();
                EnsureProjectReady(project);
            }

            host.ClearErrors();
            await PlaybackManager.Inst.RenderMixdown(project, outputPath);
            var renderErrors = host.TakeErrors();
            if (renderErrors.Length > 0) {
                throw new HeadlessRenderException(string.Join(Environment.NewLine, renderErrors));
            }
            if (!File.Exists(outputPath)) {
                throw new HeadlessRenderException($"Render failed; output was not written: {outputPath}");
            }
            if (new FileInfo(outputPath).Length <= 46) {
                throw new HeadlessRenderException($"Render failed; output contains no audio data: {outputPath}");
            }
        }

        private static void ApplyOverrides(UProject project, RenderJob job) {
            var singer = string.IsNullOrWhiteSpace(job.Singer)
                ? null
                : ResolveSinger(job.Singer);
            var phonemizerFactory = string.IsNullOrWhiteSpace(job.Phonemizer)
                ? null
                : ResolvePhonemizer(job.Phonemizer);
            var renderer = string.IsNullOrWhiteSpace(job.Renderer)
                ? null
                : ResolveRenderer(job.Renderer);
            var resampler = string.IsNullOrWhiteSpace(job.Resampler)
                ? null
                : ResolveResampler(job.Resampler);
            var wavtool = string.IsNullOrWhiteSpace(job.Wavtool)
                ? null
                : ResolveWavtool(job.Wavtool);

            foreach (var track in project.tracks) {
                if (track.RendererSettings == null) {
                    track.RendererSettings = new URenderSettings();
                }
                if (singer != null) {
                    track.Singer = singer;
                }
                if (phonemizerFactory != null) {
                    track.Phonemizer = phonemizerFactory.Create();
                }
                if (renderer != null) {
                    track.RendererSettings.renderer = renderer;
                    track.RendererSettings.Renderer = null;
                }
                if (resampler != null) {
                    track.RendererSettings.resampler = resampler;
                    track.RendererSettings.Resampler = null;
                }
                if (wavtool != null) {
                    track.RendererSettings.wavtool = wavtool;
                    track.RendererSettings.Wavtool = null;
                }
            }
        }

        private static string RequireInputPath(string inputPath) {
            if (string.IsNullOrWhiteSpace(inputPath)) {
                throw new HeadlessRenderException("Missing required input path.");
            }
            var fullPath = Path.GetFullPath(inputPath);
            if (!File.Exists(fullPath)) {
                throw new HeadlessRenderException($"Input project not found: {fullPath}");
            }
            return fullPath;
        }

        private static string RequireOutputPath(string outputPath) {
            if (string.IsNullOrWhiteSpace(outputPath)) {
                throw new HeadlessRenderException("Missing required output path.");
            }
            return Path.GetFullPath(outputPath);
        }

        private static void EnsureOutputWritable(string outputPath) {
            try {
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir)) {
                    Directory.CreateDirectory(dir);
                }
                var exists = File.Exists(outputPath);
                using (File.Open(
                    outputPath,
                    exists ? FileMode.Open : FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite)) {
                }
                if (!exists) {
                    File.Delete(outputPath);
                }
            } catch (Exception e) {
                throw new HeadlessRenderException($"Output is not writable: {outputPath}", e);
            }
        }

        internal static void EnsureProjectReady(UProject project) {
            var voiceTrackNos = project.parts
                .OfType<UVoicePart>()
                .Select(part => part.trackNo)
                .Distinct()
                .ToHashSet();
            foreach (var trackNo in voiceTrackNos) {
                var track = project.tracks[trackNo];
                if (track.Singer == null || !track.Singer.Found) {
                    throw new HeadlessRenderException(
                        $"Singer not found for track {trackNo + 1}: {track.singer ?? track.Singer?.Name ?? "(none)"}");
                }
                if (track.RendererSettings.Renderer == null) {
                    throw new HeadlessRenderException(
                        $"Renderer not found for track {trackNo + 1}: {track.RendererSettings.renderer ?? "(none)"}");
                }
                if (track.RendererSettings.Renderer.SingerType != track.Singer.SingerType) {
                    throw new HeadlessRenderException(
                        $"Renderer {track.RendererSettings.Renderer} is not supported for singer {track.Singer.Name}.");
                }
            }
            var staleParts = project.parts
                .OfType<UVoicePart>()
                .Where(part => !part.PhonemesUpToDate)
                .ToArray();
            if (staleParts.Length > 0) {
                throw new HeadlessRenderException("Phonemization did not complete for all voice parts.");
            }
            var silentParts = project.parts
                .OfType<UVoicePart>()
                .Where(part => HasRenderableNotes(part) && part.renderPhrases.Count == 0)
                .ToArray();
            if (silentParts.Length > 0) {
                var names = string.Join(", ", silentParts.Select(part => part.DisplayName));
                var details = silentParts
                    .SelectMany(part => part.phonemes)
                    .Where(phoneme => phoneme.Error)
                    .Select(phoneme => FormatException(phoneme.ErrorException))
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .Concat(voiceTrackNos
                        .SelectMany(trackNo => project.tracks[trackNo].Singer?.Errors ?? Array.Empty<string>()))
                    .Distinct()
                    .ToArray();
                var suffix = details.Length == 0 ? string.Empty : $" Details: {string.Join("; ", details)}";
                throw new HeadlessRenderException(
                    $"No render phrases were generated for voice part(s): {names}. Check singer, phonemizer, and aliases.{suffix}");
            }
        }

        internal static void ApplyAutomaticPitch(UProject project, CancellationToken cancellationToken) {
            if (!project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
                throw new HeadlessRenderException("The project does not support pitch deviation curves.");
            }
            foreach (var part in project.parts.OfType<UVoicePart>()) {
                cancellationToken.ThrowIfCancellationRequested();
                var userCurve = part.curves.FirstOrDefault(curve => curve.abbr == Format.Ustx.PITD);
                var renderer = project.tracks[part.trackNo].RendererSettings.Renderer;
                if (renderer == null || !renderer.SupportsRenderPitch) {
                    throw new HeadlessRenderException("The selected renderer does not support automatic pitch generation.");
                }

                var points = new Dictionary<int, int>();
                foreach (var phrase in part.renderPhrases.AsEnumerable().Reverse()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = renderer.LoadRenderedPitch(phrase);
                    if (result == null) {
                        continue;
                    }
                    for (var index = 0; index < result.tones.Length; index++) {
                        if (result.tones[index] < 0) {
                            continue;
                        }
                        var x = phrase.position - part.position + (int)result.ticks[index];
                        if (result.ticks[index] < 0
                            && (index + 1 >= result.ticks.Length || result.ticks[index + 1] <= 0)) {
                            continue;
                        }
                        if (x >= phrase.position + phrase.duration) {
                            index = result.tones.Length - 1;
                        }
                        var pitchIndex = Math.Clamp(
                            (x - (phrase.position - part.position - phrase.leading)) / 5,
                            0,
                            phrase.pitches.Length - 1);
                        var y = (int)(result.tones[index] * 100 - phrase.pitchesBeforeDeviation[pitchIndex]);
                        if (y > descriptor.min) {
                            var normalizedX = (int)Math.Round(x / (double)UCurve.interval) * UCurve.interval;
                            points[normalizedX] = Math.Clamp(y, (int)descriptor.min, (int)descriptor.max);
                        }
                    }
                }
                if (points.Count == 0) {
                    continue;
                }
                if (userCurve != null) {
                    MergeUserPitch(points, userCurve, descriptor);
                }
                part.curves.RemoveAll(curve => curve.abbr == Format.Ustx.PITD);
                var ordered = points.OrderBy(point => point.Key).ToArray();
                part.curves.Add(new UCurve(descriptor) {
                    xs = ordered.Select(point => point.Key).ToList(),
                    ys = ordered.Select(point => point.Value).ToList(),
                });
            }
        }

        private static void MergeUserPitch(
                IDictionary<int, int> automaticPoints,
                UCurve userCurve,
                UExpressionDescriptor descriptor) {
            var userPoints = userCurve.xs
                .Zip(userCurve.ys, (x, y) => (X: x, Y: Math.Clamp(y, (int)descriptor.min, (int)descriptor.max)))
                .GroupBy(point => point.X)
                .Select(group => group.Last())
                .OrderBy(point => point.X)
                .ToArray();
            if (userPoints.Length == 0) {
                return;
            }

            // A brush stroke produces tightly spaced points. A larger gap means
            // the user stopped drawing, so the learned AI pitch remains visible
            // and audible between strokes instead of being overwritten globally.
            var segments = new List<List<(int X, int Y)>>();
            foreach (var point in userPoints) {
                if (segments.Count == 0 || point.X - segments[^1][^1].X > 60) {
                    segments.Add(new List<(int X, int Y)>());
                }
                segments[^1].Add(point);
            }

            foreach (var segment in segments) {
                if (segment.Count == 1) {
                    automaticPoints[segment[0].X] = segment[0].Y;
                    continue;
                }
                var start = segment[0].X;
                var end = segment[^1].X;
                foreach (var x in automaticPoints.Keys.Where(x => x >= start && x <= end).ToArray()) {
                    var rightIndex = segment.FindIndex(point => point.X >= x);
                    if (rightIndex <= 0) {
                        automaticPoints[x] = segment[0].Y;
                        continue;
                    }
                    var left = segment[rightIndex - 1];
                    var right = segment[rightIndex];
                    var progress = (x - left.X) / (double)Math.Max(1, right.X - left.X);
                    automaticPoints[x] = (int)Math.Round(left.Y + (right.Y - left.Y) * progress);
                }
                foreach (var point in segment) {
                    automaticPoints[point.X] = point.Y;
                }
            }
        }

        private static string? FormatException(Exception? exception) {
            if (exception == null) return null;
            var messages = new List<string>();
            for (var current = exception; current != null; current = current.InnerException) {
                if (!string.IsNullOrWhiteSpace(current.Message)) messages.Add(current.Message);
            }
            return string.Join(" -> ", messages.Distinct());
        }

        private static bool HasRenderableNotes(UVoicePart part) {
            return part.notes.Any(note =>
                !string.IsNullOrWhiteSpace(note.lyric) &&
                !string.Equals(note.lyric, "R", StringComparison.OrdinalIgnoreCase));
        }

        private static USinger ResolveSinger(string value) {
            var singerValue = value.Replace("%VOICE%", "");
            var singer = SingerManager.Inst.GetSinger(singerValue);
            if (singer != null) {
                return singer;
            }

            var candidates = SingerManager.Inst.Singers.Values.Distinct().ToArray();
            singer = candidates.FirstOrDefault(s => MatchesSinger(s, singerValue));
            if (singer != null) {
                return singer;
            }

            if (Directory.Exists(singerValue)) {
                var fullPath = Path.GetFullPath(singerValue).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                singer = candidates.FirstOrDefault(s =>
                    SamePath(s.Location, fullPath) ||
                    SamePath(s.BasePath, fullPath));
                if (singer != null) {
                    return singer;
                }
            }
            throw new HeadlessRenderException($"Singer not found: {value}");
        }

        private static bool MatchesSinger(USinger singer, string value) {
            return EqualsIgnoreCase(singer.Id, value) ||
                EqualsIgnoreCase(singer.Name, value) ||
                EqualsIgnoreCase(singer.LocalizedName, value) ||
                (singer.LocalizedNames?.Values.Any(name => EqualsIgnoreCase(name, value)) ?? false);
        }

        internal static PhonemizerFactory ResolvePhonemizer(string value) {
            var factory = PhonemizerFactory.Get(value);
            if (factory != null) {
                return factory;
            }
            factory = PhonemizerFactory.GetAll().FirstOrDefault(f =>
                EqualsIgnoreCase(f.name, value) ||
                EqualsIgnoreCase(f.tag, value) ||
                EqualsIgnoreCase(f.type.Name, value) ||
                EqualsIgnoreCase(f.type.FullName, value));
            if (factory == null) {
                throw new HeadlessRenderException($"Phonemizer not found: {value}");
            }
            return factory;
        }

        internal static string ResolveRenderer(string value) {
            var renderer = KnownRenderers.FirstOrDefault(r => EqualsIgnoreCase(r, value));
            renderer ??= value;
            if (Renderers.CreateRenderer(renderer) == null) {
                throw new HeadlessRenderException($"Renderer not found: {value}");
            }
            return renderer;
        }

        private static string ResolveResampler(string value) {
            var resampler = ToolsManager.Inst.Resamplers.FirstOrDefault(r => EqualsIgnoreCase(r.ToString(), value));
            if (resampler == null) {
                throw new HeadlessRenderException($"Resampler not found: {value}");
            }
            return resampler.ToString();
        }

        private static string ResolveWavtool(string value) {
            var wavtool = ToolsManager.Inst.Wavtools.FirstOrDefault(w => EqualsIgnoreCase(w.ToString(), value));
            if (wavtool == null) {
                throw new HeadlessRenderException($"Wavtool not found: {value}");
            }
            return wavtool.ToString();
        }

        private static bool EqualsIgnoreCase(string? left, string? right) {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static bool SamePath(string? left, string right) {
            if (string.IsNullOrWhiteSpace(left)) {
                return false;
            }
            var fullPath = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return EqualsIgnoreCase(fullPath, right);
        }
    }
}
