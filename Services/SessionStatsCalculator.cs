using System;
using System.Collections.Generic;
using System.Linq;
using NirZonshine.NINA.OvernightCaptureDiagnostics.Models;

namespace NirZonshine.NINA.OvernightCaptureDiagnostics.Services {
    public class SessionStatsCalculator {

        public void CalculateStatistics(SessionData session, bool enableDebugLogging = false) {
            double totalNightIntegration = 0;

            foreach (var target in session.Targets) {
                double pixelScale = session.Equipment.PixelScaleArcsec > 0 ? session.Equipment.PixelScaleArcsec : 2.15;
                CalculateTargetStatistics(target, pixelScale, session.Equipment.CameraTempSetpoint);
                totalNightIntegration += target.TotalIntegrationSeconds;
            }

            session.TotalNightIntegrationSeconds = totalNightIntegration;

            if (session.SessionEnd > session.SessionStart) {
                double totalSecs = (session.SessionEnd - session.SessionStart).TotalSeconds;
                session.TotalOverheadSeconds = Math.Max(0, totalSecs - totalNightIntegration);
            }

            // Calculate Active Imaging Duty Cycle
            var allLightFrames = session.Targets
                .SelectMany(t => t.Frames.Where(f => !f.IsCalibrationFrame))
                .OrderBy(f => f.Timestamp)
                .ToList();

            if (allLightFrames.Any()) {
                var firstLightStart = allLightFrames.First().Timestamp;
                var lastLightEnd = allLightFrames.Max(f => f.Timestamp.AddSeconds(f.ExposureSeconds));
                double activeSpanSeconds = (lastLightEnd - firstLightStart).TotalSeconds;
                if (activeSpanSeconds > 0) {
                    session.ImagingDutyCycle = (session.TotalNightIntegrationSeconds / activeSpanSeconds) * 100.0;
                } else {
                    session.ImagingDutyCycle = 0;
                }
                if (enableDebugLogging) {
                    global::NINA.Core.Utility.Logger.Info($"[OCD Debug] Active Imaging Duty Cycle: {session.ImagingDutyCycle:F1}% (Integration: {session.TotalNightIntegrationSeconds:F0}s, Active Span: {activeSpanSeconds:F0}s)");
                }
            } else {
                session.ImagingDutyCycle = 0;
            }

            // Calculate Astronomical Darkness & Dark Sky Efficiency
            double lat = session.Equipment.SiteLatitude;
            double lon = session.Equipment.SiteLongitude;

            if (Math.Abs(lat) < 0.0001 && Math.Abs(lon) < 0.0001) {
                session.AstroDusk = null;
                session.AstroDawn = null;
                session.AstroDarknessDuration = TimeSpan.Zero;
                session.AstroDarknessEfficiency = null;
                session.UsedNauticalFallback = false;
                if (enableDebugLogging) {
                    global::NINA.Core.Utility.Logger.Info("[OCD Debug] AstroUtils: Site coordinates (0,0) / missing GPS. Skipping Astronomical Darkness calculation.");
                }
            } else {
                DateTime astroAnchorStart = session.SessionStart != default ? session.SessionStart : (allLightFrames.Any() ? allLightFrames.First().Timestamp : DateTime.Now);
                var window = AstroUtils.GetAstronomicalNightWindow(astroAnchorStart, lat, lon);
                session.AstroDusk = window.Dusk;
                session.AstroDawn = window.Dawn;
                session.AstroDarknessDuration = window.Duration;
                session.UsedNauticalFallback = window.UsedNauticalFallback;

                if (enableDebugLogging) {
                    string duskStr = window.Dusk.HasValue ? window.Dusk.Value.ToString("HH:mm:ss") : "N/A";
                    string dawnStr = window.Dawn.HasValue ? window.Dawn.Value.ToString("HH:mm:ss") : "N/A";
                    global::NINA.Core.Utility.Logger.Info($"[OCD Debug] AstroUtils: Anchor Date={astroAnchorStart:yyyy-MM-dd HH:mm}, Dusk={duskStr}, Dawn={dawnStr}, Duration={window.Duration}, Nautical Fallback={window.UsedNauticalFallback}, Target Altitude={window.TargetSunAltitude}°");
                }

                if (window.Dusk.HasValue && window.Dawn.HasValue && window.Duration.TotalSeconds > 0 && allLightFrames.Any()) {
                    long duskTicks = window.Dusk.Value.Ticks;
                    long dawnTicks = window.Dawn.Value.Ticks;
                    double totalClippedSeconds = 0;

                    foreach (var f in allLightFrames) {
                        long fStart = f.Timestamp.Ticks;
                        long fEnd = f.Timestamp.AddSeconds(f.ExposureSeconds).Ticks;
                        long clipStart = Math.Max(fStart, duskTicks);
                        long clipEnd = Math.Min(fEnd, dawnTicks);
                        long overlap = Math.Max(0, clipEnd - clipStart);
                        totalClippedSeconds += overlap / (double)TimeSpan.TicksPerSecond;
                    }

                    session.AstroDarknessEfficiency = Math.Min(100.0, (totalClippedSeconds / window.Duration.TotalSeconds) * 100.0);

                    if (enableDebugLogging) {
                        global::NINA.Core.Utility.Logger.Info($"[OCD Debug] Dark Sky Efficiency: {session.AstroDarknessEfficiency.Value:F1}% ({totalClippedSeconds:F0}s clipped dark integration / {window.Duration.TotalSeconds:F0}s dark sky window)");
                    }
                } else {
                    session.AstroDarknessEfficiency = null;
                    if (enableDebugLogging) {
                        global::NINA.Core.Utility.Logger.Info("[OCD Debug] Dark Sky Efficiency: Set to N/A (No valid dark sky window or no light frames).");
                    }
                }
            }

            // Calculate Thermal Focus Slope (Steps / °C) across all AF runs
            var allAfRuns = session.Targets.SelectMany(t => t.AutofocusRuns).OrderBy(a => a.Timestamp).ToList();
            if (allAfRuns.Count >= 2) {
                double minTemp = allAfRuns.Min(a => a.Temperature);
                double maxTemp = allAfRuns.Max(a => a.Temperature);
                if (Math.Abs(maxTemp - minTemp) >= 0.5) {
                    var minRun = allAfRuns.First(a => a.Temperature == minTemp);
                    var maxRun = allAfRuns.First(a => a.Temperature == maxTemp);
                    session.ThermalFocusSlopeStepsPerDegree = Math.Abs(maxRun.BestPosition - minRun.BestPosition) / (maxTemp - minTemp);
                }
            }

            // Calculate Master Night Score (0 - 100)
            if (session.Targets.Any()) {
                session.MasterQualityScore = session.Targets.Average(t => t.QualityScore);
            } else {
                session.MasterQualityScore = 100.0;
            }

            // Calculate Storage Size
            long storage = 0;
            foreach (var target in session.Targets) {
                foreach (var frame in target.Frames) {
                    try {
                        var fi = new System.IO.FileInfo(frame.FileName);
                        if (fi.Exists) {
                            storage += fi.Length;
                        }
                    } catch { }
                }
            }
            session.TotalStorageBytes = storage;

            // Calculate Power Telemetry Statistics (Trapezoidal Integration)
            if (session.TelemetrySamples.Any()) {
                var sortedSamples = session.TelemetrySamples.OrderBy(s => s.Timestamp).ToList();

                // 1. Trapezoidal Capacity Integration (Ah)
                double totalAh = 0;
                for (int i = 0; i < sortedSamples.Count - 1; i++) {
                    var s1 = sortedSamples[i];
                    var s2 = sortedSamples[i + 1];
                    if (s1.CurrentAmps.HasValue && s2.CurrentAmps.HasValue) {
                        double dtSec = (s2.Timestamp - s1.Timestamp).TotalSeconds;
                        if (dtSec > 0 && dtSec < 7200) {
                            totalAh += ((s1.CurrentAmps.Value + s2.CurrentAmps.Value) / 2.0) * (dtSec / 3600.0);
                        }
                    }
                }
                session.TotalPowerConsumedAh = totalAh;

                // 2. Trapezoidal Energy Integration (Wh)
                double totalWh = 0;
                for (int i = 0; i < sortedSamples.Count - 1; i++) {
                    var s1 = sortedSamples[i];
                    var s2 = sortedSamples[i + 1];
                    if (s1.PowerWatts.HasValue && s2.PowerWatts.HasValue) {
                        double dtSec = (s2.Timestamp - s1.Timestamp).TotalSeconds;
                        if (dtSec > 0 && dtSec < 7200) {
                            totalWh += ((s1.PowerWatts.Value + s2.PowerWatts.Value) / 2.0) * (dtSec / 3600.0);
                        }
                    }
                }
                session.TotalPowerConsumedWh = totalWh;

                // 3. Summary Power Averages
                var vList = sortedSamples.Where(s => s.Voltage.HasValue && s.Voltage.Value > 0).Select(s => s.Voltage!.Value).ToList();
                if (vList.Any()) session.AverageVoltage = vList.Average();

                var aList = sortedSamples.Where(s => s.CurrentAmps.HasValue && s.CurrentAmps.Value >= 0).Select(s => s.CurrentAmps!.Value).ToList();
                if (aList.Any()) session.AverageCurrentAmps = aList.Average();

                var pList = sortedSamples.Where(s => s.PowerWatts.HasValue && s.PowerWatts.Value >= 0).Select(s => s.PowerWatts!.Value).ToList();
                if (pList.Any()) session.PeakPowerWatts = pList.Max();

                // Derived Fallbacks if only one metric was available
                if (session.TotalPowerConsumedAh == 0 && session.TotalPowerConsumedWh > 0) {
                    double v = session.AverageVoltage > 0 ? session.AverageVoltage : 12.0;
                    session.TotalPowerConsumedAh = session.TotalPowerConsumedWh / v;
                } else if (session.TotalPowerConsumedWh == 0 && session.TotalPowerConsumedAh > 0) {
                    double v = session.AverageVoltage > 0 ? session.AverageVoltage : 12.0;
                    session.TotalPowerConsumedWh = session.TotalPowerConsumedAh * v;
                }

                // Merge environmental readings from telemetry into WeatherSamples
                foreach (var sample in sortedSamples) {
                    session.WeatherSamples.Add(new WeatherSample {
                        Timestamp = sample.Timestamp,
                        AmbientTemperature = sample.AmbientTemperature ?? double.NaN,
                        Humidity = sample.Humidity ?? double.NaN,
                        DewPoint = sample.DewPoint ?? double.NaN,
                        SkyQuality = sample.SkyQuality ?? 0,
                        CloudCover = sample.CloudCover ?? 0,
                        PowerWatts = sample.PowerWatts,
                        Voltage = sample.Voltage,
                        DewHeaterDuty = sample.DewHeaterDuty
                    });
                }

                var validDewDuty = sortedSamples
                    .Where(s => s.DewHeaterDuty.HasValue)
                    .Select(s => s.DewHeaterDuty!.Value)
                    .ToList();

                if (validDewDuty.Any()) {
                    session.DewHeaterMin = validDewDuty.Min();
                    session.DewHeaterMax = validDewDuty.Max();
                    session.DewHeaterAvg = validDewDuty.Average();
                    session.DewHeaterStatus = $"Active ({session.DewHeaterAvg.Value:F0}% avg)";
                }

                var validCoolerDuty = sortedSamples
                    .Where(s => s.CoolerPower.HasValue && s.CoolerPower.Value >= 0)
                    .Select(s => s.CoolerPower!.Value)
                    .ToList();

                if (validCoolerDuty.Any()) {
                    session.CoolerPowerMin = validCoolerDuty.Min();
                    session.CoolerPowerMax = validCoolerDuty.Max();
                    session.CoolerPowerAvg = validCoolerDuty.Average();
                }
            }

            // Calculate Environmental & Weather Summaries
            if (session.WeatherSamples.Any()) {
                var validTemps = session.WeatherSamples
                    .Where(w => !double.IsNaN(w.AmbientTemperature) && w.AmbientTemperature > -60 && w.AmbientTemperature < 80)
                    .Select(w => w.AmbientTemperature)
                    .ToList();
                if (validTemps.Any()) {
                    session.AmbientTempMin = validTemps.Min();
                    session.AmbientTempMax = validTemps.Max();
                    session.AmbientTempAvg = validTemps.Average();
                }

                var validHum = session.WeatherSamples
                    .Where(w => !double.IsNaN(w.Humidity) && w.Humidity > 0 && w.Humidity <= 100)
                    .Select(w => w.Humidity)
                    .ToList();
                if (validHum.Any()) {
                    session.HumidityMin = validHum.Min();
                    session.HumidityMax = validHum.Max();
                    session.HumidityAvg = validHum.Average();
                }

                var validDew = session.WeatherSamples
                    .Where(w => !double.IsNaN(w.DewPoint) && w.DewPoint > -60 && w.DewPoint < 80)
                    .Select(w => w.DewPoint)
                    .ToList();
                if (validDew.Any()) {
                    session.DewPointMin = validDew.Min();
                    session.DewPointMax = validDew.Max();
                    session.DewPointAvg = validDew.Average();
                }

                var sqmSamples = session.WeatherSamples.Where(w => !double.IsNaN(w.SkyQuality) && w.SkyQuality > 0).Select(w => w.SkyQuality).ToList();
                if (sqmSamples.Any()) {
                    session.SqmAvg = sqmSamples.Average();
                }

                var validMargins = session.WeatherSamples
                    .Where(w => !double.IsNaN(w.AmbientTemperature) && !double.IsNaN(w.DewPoint) && w.AmbientTemperature > -60 && w.DewPoint > -60)
                    .Select(w => w.AmbientTemperature - w.DewPoint)
                    .ToList();
                if (validMargins.Any()) {
                    session.MinDewPointMargin = validMargins.Min();

                    if (session.MinDewPointMargin < 2.5) {
                        session.MasterAnomalies.Add(new AnomalyRecord {
                            Severity = AnomalySeverity.Warning,
                            Category = "Environmental",
                            Description = $"Ambient temperature approached within {session.MinDewPointMargin:F1}°C of the dew point during the session. Risk of optical dew formation."
                        });
                    }
                }
            }
        }

        private static void CalculateTargetStatistics(TargetSessionData target, double pixelScaleArcsec, double setpoint) {
            var lights = target.Frames.Where(f => !f.IsCalibrationFrame).ToList();
            target.TotalLightFrames = lights.Count;
            target.TotalIntegrationSeconds = lights.Sum(f => f.ExposureSeconds);
            target.RejectedFrames = lights.Count(f => f.Rejected);

            if (!lights.Any()) {
                target.QualityScore = 100.0;
                return;
            }

            // HFR Stats
            var hfrs = lights.Select(f => f.HFR).Where(h => h > 0).ToList();
            if (hfrs.Any()) {
                target.HfrMin = hfrs.Min();
                target.HfrMax = hfrs.Max();
                target.HfrAvg = hfrs.Average();
                target.HfrMedian = GetMedian(hfrs);
                target.HfrStdDev = GetStdDev(hfrs, target.HfrAvg);
            }

            // Star Count Stats (Full Min, Max, Mean, Median, StdDev)
            var stars = lights.Select(f => (double)f.StarCount).Where(s => s > 0).ToList();
            if (stars.Any()) {
                target.StarCountMin = (int)stars.Min();
                target.StarCountMax = (int)stars.Max();
                target.StarCountAvg = stars.Average();
                target.StarCountMedian = GetMedian(stars);
                target.StarCountStdDev = GetStdDev(stars, target.StarCountAvg);
            }

            // Guiding RMS Stats (Converted from guide pixels to arcseconds, excluding RMS = 0)
            var unguidedFrames = lights.Where(f => f.GuideTotalRms <= 0).ToList();
            target.UnguidedFrameCount = unguidedFrames.Count;

            var guidedFrames = lights.Where(f => f.GuideTotalRms > 0).ToList();
            if (guidedFrames.Any()) {
                var rmsArcsecList = guidedFrames.Select(f => f.GuideTotalRms).OrderBy(v => v).ToList();
                target.GuideRmsMin = rmsArcsecList.Min();
                target.GuideRmsMax = rmsArcsecList.Max();
                target.GuideTotalRmsAvg = rmsArcsecList.Average();
                target.GuideRmsMedian = GetMedian(rmsArcsecList);
                target.GuideRmsStdDev = GetStdDev(rmsArcsecList, target.GuideTotalRmsAvg);
                target.GuideMaxRmsSpike = target.GuideRmsMax;

                var raList = guidedFrames.Select(f => f.GuideRaRms).Where(r => r > 0).ToList();
                if (raList.Any()) target.GuideRaRmsAvg = raList.Average();

                var decList = guidedFrames.Select(f => f.GuideDecRms).Where(r => r > 0).ToList();
                if (decList.Any()) target.GuideDecRmsAvg = decList.Average();
            }

            // Sensor Temp Stats
            var validSensorTemps = lights.Where(f => f.CameraTemperature.HasValue).Select(f => f.CameraTemperature.Value).OrderBy(t => t).ToList();
            if (validSensorTemps.Any()) {
                target.SensorTempMin = validSensorTemps.First();
                target.SensorTempMax = validSensorTemps.Last();
                target.SensorTempAvg = validSensorTemps.Average();
                target.SensorTempMedian = validSensorTemps[validSensorTemps.Count / 2];

                double referenceTemp = target.SensorTempMedian.Value;

                foreach (var frame in lights.Where(f => f.CameraTemperature.HasValue)) {
                    if (Math.Abs(frame.CameraTemperature.Value - referenceTemp) > 2.0) {
                        target.AbnormalSensorTempFrames++;
                        // We will just flag it in Anomalies during the evaluation loop below, or right here.
                        // Actually, let's flag it here, and the evaluation loop can pick it up or we just add it to Anomalies.
                    }
                }
            }

            // Sub-Frame Rejection & Health Engine Evaluation
            target.GoodFrameCount = 0;
            target.BadFrameCount = 0;
            target.BadHfrCount = 0;
            target.BadStarCount = 0;
            target.BadRmsCount = 0;
            target.ExplicitRejectedCount = 0;
            target.Anomalies.Clear();

            foreach (var f in lights) {
                bool isBad = false;
                var reasons = new List<string>();

                if (f.Rejected) {
                    isBad = true;
                    reasons.Add("Explicitly Rejected by N.I.N.A");
                    target.ExplicitRejectedCount++;
                }

                if (f.HFR > 0 && target.HfrMedian > 0) {
                    if (f.HFR > target.HfrMedian + (2.0 * target.HfrStdDev) || f.HFR > target.HfrMedian * 1.30) {
                        isBad = true;
                        reasons.Add($"HFR Spike ({f.HFR:F2} px vs Median {target.HfrMedian:F2} px)");
                        target.BadHfrCount++;
                    }
                }

                if (f.StarCount > 0 && target.StarCountMedian > 0) {
                    if (f.StarCount < target.StarCountMedian * 0.50) {
                        isBad = true;
                        reasons.Add($"Star Count Drop ({f.StarCount} stars vs Median {target.StarCountMedian:F0} stars)");
                        target.BadStarCount++;
                    }
                }

                if (f.GuideTotalRms > 0 && target.GuideRmsMedian > 0) {
                    double rmsArcsec = f.GuideTotalRms;
                    double minRmsFloor = Math.Max(1.5, pixelScaleArcsec * 0.75);
                    bool exceedsStdDev = (rmsArcsec > target.GuideRmsMedian + (3.0 * target.GuideRmsStdDev));
                    bool exceedsMultiplier = (rmsArcsec > target.GuideRmsMedian * 2.0);
                    if ((exceedsStdDev || exceedsMultiplier) && rmsArcsec > minRmsFloor) {
                        isBad = true;
                        reasons.Add($"Guiding RMS Spike ({rmsArcsec:F2}\" vs Median {target.GuideRmsMedian:F2}\")");
                        target.BadRmsCount++;
                    }
                }

                if (f.CameraTemperature.HasValue && target.SensorTempMedian.HasValue) {
                    double referenceTemp = target.SensorTempMedian.Value;
                    if (Math.Abs(f.CameraTemperature.Value - referenceTemp) > 2.0) {
                        target.Anomalies.Add(new AnomalyRecord {
                            Timestamp = f.Timestamp,
                            TargetName = target.TargetName,
                            Category = "Sensor Temp Deviation",
                            Description = $"Sensor Temp Deviation ({f.CameraTemperature.Value:F1}°C vs Median {referenceTemp:F1}°C)",
                            Severity = AnomalySeverity.Warning,
                            Value = f.CameraTemperature.Value,
                            ExpectedValue = referenceTemp
                        });
                        // target.AbnormalSensorTempFrames is already counted above.
                    }
                }

                if (isBad) {
                    f.IsBadFrame = true;
                    f.BadFrameReason = string.Join("; ", reasons);
                    target.BadFrameCount++;

                    // Log Anomaly Record
                    target.Anomalies.Add(new AnomalyRecord {
                        Timestamp = f.Timestamp,
                        TargetName = target.TargetName,
                        Category = "Sub-Frame Health Rejection",
                        Description = $"Frame flagged as sub-optimal: {f.BadFrameReason}",
                        Severity = AnomalySeverity.Warning,
                        Value = f.HFR,
                        ExpectedValue = target.HfrMedian
                    });
                } else {
                    f.IsBadFrame = false;
                    f.BadFrameReason = string.Empty;
                    target.GoodFrameCount++;
                }
            }

            // Calculate Pre-Flip and Post-Flip performance metrics (30 min window before & after each flip)
            foreach (var flip in target.MeridianFlips) {
                DateTime flipTime = flip.Timestamp;

                var preFrames = lights.Where(f => f.Timestamp >= flipTime.AddMinutes(-30) && f.Timestamp < flipTime).ToList();
                var postFrames = lights.Where(f => f.Timestamp > flipTime && f.Timestamp <= flipTime.AddMinutes(30)).ToList();

                flip.PreFlipFrameCount = preFrames.Count;
                flip.PostFlipFrameCount = postFrames.Count;

                if (preFrames.Any()) {
                    var preHfrs = preFrames.Where(f => f.HFR > 0).Select(f => f.HFR).ToList();
                    if (preHfrs.Any()) flip.PreFlipHfr = preHfrs.Average();

                    var preStars = preFrames.Where(f => f.StarCount > 0).Select(f => (double)f.StarCount).ToList();
                    if (preStars.Any()) flip.PreFlipStarCount = preStars.Average();

                    var preRms = preFrames.Where(f => f.GuideTotalRms > 0).Select(f => f.GuideTotalRms).ToList();
                    if (preRms.Any()) flip.PreFlipRms = preRms.Average();
                }

                if (postFrames.Any()) {
                    var postHfrs = postFrames.Where(f => f.HFR > 0).Select(f => f.HFR).ToList();
                    if (postHfrs.Any()) flip.PostFlipHfr = postHfrs.Average();

                    var postStars = postFrames.Where(f => f.StarCount > 0).Select(f => (double)f.StarCount).ToList();
                    if (postStars.Any()) flip.PostFlipStarCount = postStars.Average();

                    var postRms = postFrames.Where(f => f.GuideTotalRms > 0).Select(f => f.GuideTotalRms).ToList();
                    if (postRms.Any()) flip.PostFlipRms = postRms.Average();
                }
            }

            // Compute Target Quality Score (0 - 100)
            double guideScore = target.GuideTotalRmsAvg > 0 ? Math.Max(0, 100 - (target.GuideTotalRmsAvg * 35.0)) : 90.0;
            double hfrScore = target.HfrStdDev > 0 ? Math.Max(0, 100 - (target.HfrStdDev * 80.0)) : 90.0;
            double rejectPenalty = target.TotalLightFrames > 0 ? ((double)target.BadFrameCount / target.TotalLightFrames) * 100.0 : 0;

            target.QualityScore = Math.Min(100.0, Math.Max(0.0, (guideScore * 0.45) + (hfrScore * 0.45) - rejectPenalty + 10.0));
        }

        // Downsampling / Data Decimation algorithm for smooth vector SVG charts
        public static List<T> DecimateSamples<T>(List<T> source, int maxPoints, Func<T, DateTime> timeSelector) {
            if (source == null || source.Count <= maxPoints || maxPoints <= 2) {
                return source ?? new List<T>();
            }

            int bucketSize = (int)Math.Ceiling((double)source.Count / maxPoints);
            var result = new List<T>();

            for (int i = 0; i < source.Count; i += bucketSize) {
                var chunk = source.Skip(i).Take(bucketSize).ToList();
                result.Add(chunk[chunk.Count / 2]); // Pick median sample of bucket
            }

            return result;
        }

        private static double GetMedian(List<double> numbers) {
            if (!numbers.Any()) return 0.0;
            var sorted = numbers.OrderBy(n => n).ToList();
            int count = sorted.Count;
            if (count % 2 == 0) {
                return (sorted[(count / 2) - 1] + sorted[count / 2]) / 2.0;
            }
            return sorted[count / 2];
        }

        private static double GetStdDev(List<double> numbers, double mean) {
            if (numbers.Count <= 1) return 0.0;
            double sumSquares = numbers.Sum(n => Math.Pow(n - mean, 2));
            return Math.Sqrt(sumSquares / (numbers.Count - 1));
        }
    }
}
