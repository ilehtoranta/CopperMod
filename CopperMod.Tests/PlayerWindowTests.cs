using System.Drawing;
using System.IO.Compression;
using NAudio.Wave;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace CopperMod.Tests;

public sealed class PlayerWindowTests
{
	[Theory]
	[InlineData(80, 25)]
	[InlineData(120, 30)]
	public void ControlsFitWithoutOverlapsEvenWithAllOptionsVisible(int columns, int rows)
	{
		using var app = Application.Create();
		using var window = new PlayerWindow(app, PlayerStartupOptions.Parse([], null), false);
		var controls = window.SubViews.Where(view => view is Button or TextField).ToArray();
		foreach (var control in controls)
			control.Visible = true;
		ButtonNamed(window, "Play").Text = "Pause";
		ButtonNamed(window, "Focus C64").Text = "Release C64";
		ButtonNamed(window, "A500").Text = "Clean";
		window.Layout(new Size(columns, rows));

		Assert.Equal(columns, window.Frame.Width);
		Assert.All(controls.OfType<Button>(), button => Assert.Equal(ShadowStyles.None, button.ShadowStyle));
		foreach (var control in controls)
		{
			Assert.True(control.Frame.Width > 0 && control.Frame.Height == 1, $"{control.Text} {control.Frame}");
			Assert.True(window.Viewport.Contains(control.Frame), $"{control.Text} {control.Frame}");
			Assert.DoesNotContain(window.SubViews, other =>
				other != control && other.Visible && other.Frame.IntersectsWith(control.Frame));
		}
	}

	[Fact]
	public void NoArchiveOrSixelHidesUnavailableControls()
	{
		using var app = Application.Create();
		using var window = new PlayerWindow(app, PlayerStartupOptions.Parse([], null), false);
		window.RefreshView();
		foreach (var name in new[] { "-Track", "+Track", "Track", "Tracks", "Mix", "Focus C64", "-Sub", "+Sub" })
			Assert.False(ButtonNamed(window, name).Visible);
		Assert.Single(window.SubViews.OfType<TextField>().Where(field => field.Visible));
	}

	[Fact]
	public void PlayPropagatesTheOriginalLoadErrorWithoutTryingToStartAudio()
	{
		using var app = Application.Create();
		var missing = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mod");
		using var window = new PlayerWindow(app, PlayerStartupOptions.Parse([missing], null), false);
		Assert.Equal(missing, Assert.Throws<FileNotFoundException>(window.TogglePlayback).FileName);
	}

	[Fact]
	public void ArchiveSelectionUpdatesTheFieldAndStopResetsPlayback()
	{
		var directory = Directory.CreateTempSubdirectory("CopperMod-window-");
		try
		{
			var data = new byte[2108];
			data[950] = 1;
			"M.K."u8.CopyTo(data.AsSpan(1080));
			var path = Path.Combine(directory.FullName, "tracks.zip");
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
			{
				foreach (var name in new[] { "one.mod", "two.mod" })
				{
					using var stream = zip.CreateEntry(name).Open();
					stream.Write(data);
				}
			}

			using var app = Application.Create();
			var player = new ModuleAudioPlayer(() => new TestOutput());
			using var window = new PlayerWindow(app, PlayerStartupOptions.Parse([path], null), false, player);
			window.TogglePlayback();
			window.RefreshView();
			Assert.True(ButtonNamed(window, "Tracks").Visible);
			ButtonNamed(window, "+Track").InvokeCommand(Command.Accept);
			Assert.Equal(1, player.ArchiveMemberIndex);
			var track = window.SubViews.OfType<TextField>().Single(field => field.Visible && field.Text == "2");
			track.Text = "1";
			ButtonNamed(window, "Track").InvokeCommand(Command.Accept);
			Assert.Equal(0, player.ArchiveMemberIndex);
			Assert.Equal(PlaybackState.Playing, player.PlaybackState);
			player.Seek(TimeSpan.FromSeconds(1));
			window.TogglePlayback();
			Assert.Equal(PlaybackState.Paused, player.PlaybackState);
			ButtonNamed(window, "Stop").InvokeCommand(Command.Accept);
			Assert.Equal(PlaybackState.Stopped, player.PlaybackState);
			Assert.Equal(TimeSpan.Zero, player.Position.Time);
			Assert.Contains(window.SubViews.OfType<Label>(), label => label.Text == "State: stopped");

			var single = Path.Combine(directory.FullName, "single.mod");
			File.WriteAllBytes(single, data);
			player.Load(single);
			window.RefreshView();
			Assert.False(ButtonNamed(window, "Tracks").Visible);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	private static Button ButtonNamed(PlayerWindow window, string name) =>
		window.SubViews.OfType<Button>().Single(button => button.Text == name);

	private sealed class TestOutput : IWavePlayer
	{
		public PlaybackState PlaybackState { get; private set; }
		public WaveFormat OutputWaveFormat { get; private set; } = new();
		public float Volume { get; set; }
		public event EventHandler<StoppedEventArgs>? PlaybackStopped;
		public void Init(IWaveProvider provider) => OutputWaveFormat = provider.WaveFormat;
		public void Play() => PlaybackState = PlaybackState.Playing;
		public void Pause() => PlaybackState = PlaybackState.Paused;
		public void Stop()
		{
			PlaybackState = PlaybackState.Stopped;
			PlaybackStopped?.Invoke(this, new StoppedEventArgs());
		}
		public void Dispose() { }
	}
}
