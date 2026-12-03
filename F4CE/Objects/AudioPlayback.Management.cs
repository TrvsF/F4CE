using NAudio.Utils;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace F4CE.Objects;

internal partial class OAudioPlayback : IDisposable
{
	private bool Disposed = false;

	// the file this is saved in, when it's one of the saved playbacks (copies of it aren't saved anywhere)
	public string SaveFile { get; set; } = null;

	// a saved playback goes by its file's name, so it's easy to find in the folder (renaming the file renames it)
	public string SaveName => SaveFile == null ? null : Path.GetFileNameWithoutExtension(SaveFile);

	public OAudioPlayback() { }

	public OAudioPlayback(OAudioPlayback Source)
	{
		PlaybackSettings = Source.PlaybackSettings;

		byte[] AudioData = Source.MemoryStream.ToArray();

		if (AudioData.Length > 0)
		{
			MemoryStream.Write(AudioData, 0, AudioData.Length);
			MemoryStream.Position = 0;
		}

		foreach (var (Child, EmplaceTime) in Source.Children)
		{
			Children.Add((new OAudioPlayback(Child), EmplaceTime));
		}
	}

	public OAudioPlayback DeepClone()
	{
		ObjectDisposedException.ThrowIf(Disposed, this);

		OAudioPlayback Clone = new(this);
		return Clone;
	}

	// A copy that's fully separate from the original: its own audio, settings and kids, so trimming or
	// changing the copy never touches the original (the copy constructor above shares the settings).
	public OAudioPlayback Duplicate()
	{
		OAudioPlayback Copy = new()
		{
			IsChild = IsChild,
			PlaybackSettings = PlaybackSettings with { },
		};

		// a take that's still being recorded isn't finished (or safe to read) yet, so it isn't copied
		byte[] AudioData = IsRecording ? [] : MemoryStream.ToArray();
		if (AudioData.Length > 0)
		{
			Copy.MemoryStream.Write(AudioData, 0, AudioData.Length);
			Copy.MemoryStream.Position = 0;
		}

		foreach (var (Child, EmplaceTime) in Children)
		{
			if (!Child.IsRecording)
			{
				Copy.Children.Add((Child.Duplicate(), EmplaceTime));
			}
		}

		return Copy;
	}

	// Loads a saved playback into this one (a track's main bar, or a kid's window): a fully separate copy of its
	// audio, settings and kids replaces what was here, so editing or clearing this afterwards can't touch the save.
	public void LoadCopyOf(OAudioPlayback Saved)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);

		// the recorder writes straight into MemoryStream until it's finished stopping, so it can't be swapped out
		if (IsRecording)
		{
			Console.WriteLine($"Can't load {Saved} while recording");
			return;
		}

		StopPlayback();

		// all copied before anything here changes
		using OAudioPlayback Copy = Saved.Duplicate();

		MemoryStream.Position = 0;
		MemoryStream.SetLength(0);
		Copy.MemoryStream.WriteTo(MemoryStream);
		MemoryStream.Position = 0;

		PlaybackSettings = Copy.PlaybackSettings;

		// The copy's list of kids is taken over whole rather than this one being cleared and filled in. Stopping
		// finishes on the audio thread, so if this was still playing, OnPlaybackStopped may be going through the
		// old list right now, and changing a list while it's being gone through throws (and takes F4CE down).
		Children = Copy.Children;
		Copy.Children = new();
	}

	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	protected virtual void Dispose(bool Disposing)
	{
		if (Disposed)
		{
			return;
		}

		if (Disposing)
		{
			StopPlayback();

			WaveIn?.StopRecording();
			WaveIn?.Dispose();
			WaveIn = null;

			Writer?.Dispose();
			Writer = null;

			Reader?.Dispose();
			Reader = null;

			OProvider = null;

			MemoryStream.Dispose();
		}

		Disposed = true;
	}

	~OAudioPlayback()
	{
		Dispose(false);
	}

	public override string ToString()
	{
		return SaveName ?? ImGuiD.ToString();
	}
}