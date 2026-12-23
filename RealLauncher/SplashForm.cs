using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace RealLauncher;

internal sealed class SplashForm : Form
{
	private readonly MemoryStream? _logoStream;

	private readonly Label _status;

	private readonly Panel _barFill;

	private readonly Timer _animTimer = new Timer
	{
		Interval = 16
	};

	private int _barPos;

	private int _barDir = 1;

	private int _dots;

	private int _frame;

	public SplashForm()
	{
		Text = "RealClient";
		ShowInTaskbar = false;
		Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
		FormBorderStyle = FormBorderStyle.None;
		ClientSize = new Size(800, 480);
		StartPosition = FormStartPosition.CenterScreen;
		BackColor = Color.FromArgb(8, 8, 8);
		Opacity = 0.0;
		Region = LauncherForm.CreateRoundedRegion(ClientSize, DeviceDpi);
		Stream manifestResourceStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("web__assets\\logo.png");
		PictureBox pictureBox = null;
		if (manifestResourceStream != null)
		{
			_logoStream = new MemoryStream();
			manifestResourceStream.CopyTo(_logoStream);
			manifestResourceStream.Dispose();
			pictureBox = new PictureBox
			{
				Image = Image.FromStream(_logoStream),
				SizeMode = PictureBoxSizeMode.Zoom,
				Size = new Size(124, 124),
				Location = new Point(338, 122),
				BackColor = Color.Transparent
			};
			Controls.Add(pictureBox);
		}
		Label value = new Label
		{
			Text = "RealClient",
			Font = new Font("Segoe UI", 22f, FontStyle.Bold),
			ForeColor = Color.White,
			BackColor = Color.Transparent,
			TextAlign = ContentAlignment.MiddleCenter,
			Location = new Point(200, 262),
			Size = new Size(400, 40)
		};
		Controls.Add(value);
		_status = new Label
		{
			Text = "Launching",
			Font = new Font("Segoe UI", 11f),
			ForeColor = Color.FromArgb(160, 160, 165),
			BackColor = Color.Transparent,
			TextAlign = ContentAlignment.MiddleCenter,
			Location = new Point(200, 306),
			Size = new Size(400, 24)
		};
		Controls.Add(_status);
		Panel panel = new Panel
		{
			Size = new Size(260, 4),
			Location = new Point(270, 348),
			BackColor = Color.FromArgb(30, 30, 34)
		};
		_barFill = new Panel
		{
			Size = new Size(64, 4),
			BackColor = Color.FromArgb(88, 101, 242)
		};
		panel.Controls.Add(_barFill);
		Controls.Add(panel);
		_animTimer.Tick += (object? _, EventArgs _) =>
		{
			_barPos += 7 * _barDir;
			if (_barPos >= 196)
			{
				_barPos = 196;
				_barDir = -1;
			}
			if (_barPos <= 0)
			{
				_barPos = 0;
				_barDir = 1;
			}
			_barFill.Location = new Point(_barPos, 0);
			if (Opacity < 1.0)
			{
				Opacity = Math.Min(1.0, Opacity + 0.08);
			}
			// Точки "Launching..." обновляем из того же таймера (~каждые 400 мс),
			// отдельный второй таймер не нужен.
			if (++_frame % 25 == 0)
			{
				_dots = (_dots + 1) % 4;
				_status.Text = "Launching" + new string('.', _dots);
			}
		};
		Shown += (object? _, EventArgs _) =>
		{
			_animTimer.Start();
		};
		FormClosed += (object? _, FormClosedEventArgs _) =>
		{
			_animTimer.Stop();
			_logoStream?.Dispose();
		};
	}
}
