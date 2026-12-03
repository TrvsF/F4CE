using NAudio.Wave;
using System;
using NCalc;

namespace F4CE.Objects;

internal partial class OSampleProviderOne : ISampleProvider
{
	private readonly ISampleProvider Source;

	public FPlaybackSettings PlaybackSettings { get; set; }
	public WaveFormat WaveFormat => Source.WaveFormat;

	public OSampleProviderOne(ISampleProvider InSource)
	{
		Source = InSource;

		if (WaveFormat.Channels != 2)
		{
			throw new InvalidOperationException("Stereo output required");
		}
	}

	public int Read(float[] Buffer, int Offset, int Count)
	{
		int Read = ReadUnprocessed(Buffer, Offset, Count);

		if (PlaybackSettings.Raw)
		{
			return Read;
		}

		return ProcessBuffer(Buffer, Offset, Read);
	}

	// Moves on by Samples of output exactly as reading them would, but without working them out: no wave
	// expression (by far the slowest part), pan or volume, just t and the pan moving on as they would. So a
	// playback started part way through starts straight away and carries on just as if it had played from the
	// start. Stops early if the audio runs out first.
	public void SkipOutput(long Samples)
	{
		float[] Scratch = new float[8192];
		float SampleRate = WaveFormat.SampleRate;

		// worked out once rather than every frame as ProcessBuffer does (the same values: settings can't change
		// while this runs, it's on the UI thread)
		double PhaseStep = 1.0 / SampleRate;
		float PanStep = PlaybackSettings.PanSpeed / SampleRate;

		while (Samples > 0)
		{
			int Read = ReadUnprocessed(Scratch, 0, (int) Math.Min(Scratch.Length, Samples));
			if (Read == 0)
			{
				break;
			}

			// Read only moves these on when it processes (not Raw)
			if (!PlaybackSettings.Raw)
			{
				for (int ReadIndex = 0; ReadIndex < Read; ReadIndex += 2)
				{
					StepPhases(PhaseStep, PanStep);
				}
			}

			Samples -= Read;
		}
	}

	// the recording after its START/E.N.D. trim and at its playback speed, before the wave expression, pan and volumes
	private int ReadUnprocessed(float[] Buffer, int Offset, int Count)
	{
		long TrimStart = AlignedTrimStart;
		long TrimEnd = AlignedTrimEnd;

		if (TrimStart > 0)
		{
			long PlaybackBase = SourcePosition - SpeedBufferCount;
			if (PlaybackBase < TrimStart)
			{
				SkipSourceSamples(TrimStart - PlaybackBase);
			}
		}

		if (TrimEnd >= 0 && SourcePosition - SpeedBufferCount >= TrimEnd)
		{
			return 0;
		}

		int Read;
		if (PlaybackSettings.PlaybackSpeed == 1f)
		{
			if (TrimEnd >= 0)
			{
				long Remaining = TrimEnd - SourcePosition;
				if (Remaining <= 0)
				{
					return 0;
				}

				Count = (int)Math.Min(Count, Remaining);
				Count -= Count % WaveFormat.Channels;
				if (Count <= 0)
				{
					return 0;
				}
			}
			Read = ReadFromSource(Buffer, Offset, Count);
		}
		else
		{
			Read = ReadWithPlaybackSpeed(Buffer, Offset, Count);
		}

		return Read;
	}

	private bool FillSpeedBuffer(int MinimumSamples)
	{
		// enough already buffered, as for most frames: nothing to read, so no need to move it all up to the front
		if (SpeedBufferCount >= MinimumSamples)
		{
			return true;
		}

		CompactSpeedBuffer();

		while (SpeedBufferCount < MinimumSamples)
		{
			EnsureSpeedBufferCapacity(SpeedBufferCount + MinimumSamples);

			int Available = SpeedBuffer.Length - SpeedBufferCount;

			long TrimEnd = AlignedTrimEnd;
			if (TrimEnd >= 0)
			{
				long Remaining = TrimEnd - SourcePosition;
				if (Remaining <= 0)
				{
					return SpeedBufferCount >= MinimumSamples;
				}

				Available = (int)Math.Min(Available, Remaining);
			}

			int Read = ReadFromSource(SpeedBuffer, SpeedBufferCount, Available);
			if (Read == 0)
			{
				return SpeedBufferCount >= MinimumSamples;
			}

			SpeedBufferCount += Read;
		}

		return true;
	}

	private double Phase;
	private float PanPhase;

	private int ProcessBuffer(float[] Buffer, int Offset, int Read)
	{
		float SampleRate = WaveFormat.SampleRate;
		float PitchScale = MathF.Pow(2f, PlaybackSettings.TransposeSemitones / 12f);
		bool PassThrough = PlaybackSettings.WaveExpression == "f";

		float RGain = 1f;
		float RFactor = 0.5f;
		for (int RIndex = PlaybackSettings.Rs; RIndex > 0; --RIndex)
		{
			RGain += RGain * (RFactor / RIndex);
		}

		for (int ReadIndex = 0; ReadIndex < Read; ReadIndex += 2)
		{
			float Frequency = Buffer[Offset + ReadIndex] * PitchScale;
			float Sample = (PassThrough ? Frequency : EvaluateWave(Frequency, (float)Phase)) * RGain;

			float Pan = MathF.Sin(2f * MathF.PI * PanPhase);

			float LeftGain = MathF.Min((1f - Pan) * 0.5f + PlaybackSettings.PanBaseVolume, 1f);
			float RightGain = MathF.Min((1f + Pan) * 0.5f + PlaybackSettings.PanBaseVolume, 1f);

			Buffer[Offset + ReadIndex] = Sample * LeftGain * PlaybackSettings.Loudness * PlaybackSettings.LeftLoundness;
			Buffer[Offset + ReadIndex + 1] = Sample * RightGain * PlaybackSettings.Loudness * PlaybackSettings.RightLoundness;

			StepPhases(1.0 / SampleRate, PlaybackSettings.PanSpeed / SampleRate);
		}

		return Read;
	}

	// moves t (for the wave expression) and the pan on by one frame; SkipOutput uses it too, so the two can't drift apart
	private void StepPhases(double PhaseStep, float PanStep)
	{
		Phase += PhaseStep;

		PanPhase += PanStep;
		if (PanPhase >= 1f || PanPhase < 0f)
		{
			PanPhase -= MathF.Floor(PanPhase); // back into 0..1 (in there, Floor is 0 and this would change nothing)
		}
	}

	private long SourcePosition;
	private float SpeedPosition;
	private float[] SpeedBuffer = [];
	private int SpeedBufferStart;
	private int SpeedBufferCount;

	private int ReadWithPlaybackSpeed(float[] Buffer, int Offset, int Count)
	{
		int Channels = WaveFormat.Channels;
		int OutputSamples = 0;

		while (OutputSamples + Channels <= Count)
		{
			int Frame0 = (int)SpeedPosition;
			int Frame1 = Frame0 + 1;

			int NextConsumedFrames = (int) (SpeedPosition + PlaybackSettings.PlaybackSpeed);
			int RequiredSamples = Math.Max(Frame1 + 1, NextConsumedFrames) * Channels;

			if (!FillSpeedBuffer(RequiredSamples))
			{
				break;
			}

			int Sample0 = SpeedBufferStart + (Frame0 * Channels);
			int Sample1 = SpeedBufferStart + (Frame1 * Channels);
			float Alpha = SpeedPosition - Frame0;

			for (int Channel = 0; Channel < Channels; ++Channel)
			{
				float A = SpeedBuffer[Sample0 + Channel];
				float B = SpeedBuffer[Sample1 + Channel];
				Buffer[Offset + OutputSamples + Channel] = A + ((B - A) * Alpha);
			}

			OutputSamples += Channels;
			SpeedPosition += PlaybackSettings.PlaybackSpeed;

			int ConsumedFrames = (int)SpeedPosition;
			if (ConsumedFrames > 0)
			{
				int ConsumedSamples = ConsumedFrames * Channels;

				SpeedPosition -= ConsumedFrames;
				SpeedBufferStart += ConsumedSamples;
				SpeedBufferCount -= ConsumedSamples;
			}
		}

		return OutputSamples;
	}

	private void CompactSpeedBuffer()
	{
		if (SpeedBufferStart == 0)
		{
			return;
		}

		Array.Copy(SpeedBuffer, SpeedBufferStart, SpeedBuffer, 0, SpeedBufferCount);
		SpeedBufferStart = 0;
	}

	private void EnsureSpeedBufferCapacity(int Capacity)
	{
		if (SpeedBuffer.Length >= Capacity)
		{
			return;
		}

		int NewCapacity = Math.Max(Capacity, Math.Max(1024, SpeedBuffer.Length * 2));
		Array.Resize(ref SpeedBuffer, NewCapacity);
	}

	private long AlignedTrimStart
	{
		get
		{
			long v = PlaybackSettings.TrimStart;
			return v - (v % WaveFormat.Channels);
		}
	}

	private long AlignedTrimEnd
	{
		get
		{
			long v = PlaybackSettings.TrimEnd;
			if (v < 0) return v; 
			return v - (v % WaveFormat.Channels);
		}
	}

	private int ReadFromSource(float[] Buffer, int Offset, int Count)
	{
		int Read = Source.Read(Buffer, Offset, Count);
		SourcePosition += Read;
		return Read;
	}

	private void SkipSourceSamples(long SamplesToSkip)
	{
		if (SpeedBufferCount > 0)
		{
			int FromBuffer = (int)Math.Min(SpeedBufferCount, SamplesToSkip);
			SpeedBufferStart += FromBuffer;
			SpeedBufferCount -= FromBuffer;
			SamplesToSkip -= FromBuffer;
		}

		float[] Temp = new float[4096];
		while (SamplesToSkip > 0)
		{
			int ToRead = (int)Math.Min(Temp.Length, SamplesToSkip);
			int Read = Source.Read(Temp, 0, ToRead);
			if (Read == 0)
			{
				break;
			}

			SourcePosition += Read;
			SamplesToSkip -= Read;
		}
	}
}