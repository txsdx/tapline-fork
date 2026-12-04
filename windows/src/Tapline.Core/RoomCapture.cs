using System.Text.Json.Serialization;

namespace Tapline.Core;

/// Which speakers a room measurement plays on.
public enum RoomSpeakers
{
    /// Each speaker on its own in one run, plus timing chirps.
    Stereo,
    Both,
    Left,
    Right,
}

public enum MeasurementQuality { Good, Fair, Noisy, Clipped }

/// <summary>Recording conditions needed to identify and analyze a sweep.</summary>
public sealed record RoomCaptureSource(string OutputId, string OutputName, int OutputRate, string InputId,
                                       int InputChannel, string? CalibrationName, FrequencyResponse? Calibration);

public sealed class RoomMeasurement
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTime Date { get; init; } = DateTime.Now;
    public required RoomSpeakers Speakers { get; init; }
    public RoomCaptureSource? Source { get; init; }
    /// Both speakers (for a stereo run: the power average of the two).
    public required FrequencyResponse Response { get; init; }
    public FrequencyResponse? Left { get; init; }
    public FrequencyResponse? Right { get; init; }
    public RoomImpulse? Impulse { get; init; }
    public RoomImpulse? LeftImpulse { get; init; }
    public RoomImpulse? RightImpulse { get; init; }
    /// Right arrival minus left arrival, seconds (stereo runs).
    public double? ArrivalDifference { get; init; }
    public bool? OppositePolarity { get; init; }
    public required double PeakDb { get; init; }
    public required double SnrDb { get; init; }
    /// The suggested microphone position it was taken at (0 … `PositionCount` - 1),
    /// null once all of them were measured.
    public int? Position { get; init; }

    [JsonIgnore]
    public FrequencyResponse? LeftResponse => Left ?? (Speakers == RoomSpeakers.Left ? Response : null);
    [JsonIgnore]
    public FrequencyResponse? RightResponse => Right ?? (Speakers == RoomSpeakers.Right ? Response : null);

    /// Clipped and noisy measurements are worth repeating.
    [JsonIgnore]
    public MeasurementQuality Quality =>
        PeakDb > -1 ? MeasurementQuality.Clipped
        : SnrDb < 20 ? MeasurementQuality.Noisy
        : SnrDb < 30 ? MeasurementQuality.Fair
        : MeasurementQuality.Good;
}

/// One multichannel run at one microphone position: every speaker of the layout in turn.
public sealed class RoomSpeakerRun
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTime Date { get; init; } = DateTime.Now;
    public RoomCaptureSource? Source { get; init; }
    /// The layout it was measured on; runs on another layout are not averaged.
    public required SpeakerLayout Layout { get; init; }
    /// The speakers measured, in channel order (responses with the microphone calibration applied).
    public required IReadOnlyList<MeasuredSpeaker> Speakers { get; init; }
    public required double PeakDb { get; init; }
    /// The suggested microphone position it was taken at (0 … `PositionCount` - 1),
    /// null once all of them were measured.
    public int? Position { get; init; }

    /// The worst speaker's signal to noise.
    [JsonIgnore]
    public double SnrDb => Speakers.Count == 0 ? 0 : Speakers.Min(s => s.SnrDb);

    [JsonIgnore]
    public MeasurementQuality Quality =>
        PeakDb > -1 ? MeasurementQuality.Clipped
        : SnrDb < 20 ? MeasurementQuality.Noisy
        : SnrDb < 30 ? MeasurementQuality.Fair
        : MeasurementQuality.Good;
}

/// One speaker of a multichannel run. `Arrival`: after the front left's, seconds (null: no timing
/// chirp found); `OppositePolarity`: against the front left (null: unclear, always for LFE channels).
public sealed record MeasuredSpeaker(int Channel, SpeakerPosition Position, FrequencyResponse Response, double? Arrival, bool? OppositePolarity,
                                     double SnrDb);
