/*
 * CameraControl.xaml.cs - part of CNC Controls Camera library
 *
 * v0.47 / 2025-11-10 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2018-2025, Io Engineering (Terje Io) - parts derived from AForge example code
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CNC.Core;
using System.Windows.Input;
using System;

// Camera capture is provided by OpenCvSharp4 (replacing the abandoned, framework-only
// AForge.NET/DirectShow stack). Device friendly-name enumeration uses DirectShowLib,
// whose VideoInputDevice enumeration order matches OpenCvSharp's DSHOW capture index.

namespace CNC.Controls.Camera
{
    /// <summary>
    /// Interaction logic for UserControl1.xaml
    /// </summary>
    public partial class CameraControl : UserControl
    {
        private static System.Windows.Point crosshairCenter = new System.Windows.Point(640d / 2d, 480d / 2d);

        private OpenCvSharp.VideoCapture capture = null;
        private Thread grabThread = null;
        private volatile bool grabbing = false;

        public delegate void MoveOffsetHandler(CameraMoveMode Mode, double XOffset, double YOffset);
        public event MoveOffsetHandler MoveOffset;

        private RenderTargetBitmap overlay = null;
        private DrawingVisual visual = null;
        private System.Windows.Media.Pen pen = null;
        private double _xOffset = 0d, _yOffset = 0d;
        private System.Windows.Point scale, offset, org_pos;

        private const double clickTargetRadius = 5d;

        public CameraControl()
        {
            InitializeComponent();

            DataContext = this;
            scale = new System.Windows.Point(crosshairCenter.X / frameHolder.Width * 2d, crosshairCenter.Y / frameHolder.Height * 2d);

            frameHolder.MouseLeftButtonDown += FrameHolder_MouseLeftButtonDown;
            frameHolder.MouseRightButtonDown += FrameHolder_MouseRightButtonDown;
        }

        private void FrameHolder_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                var pos = e.GetPosition(frameHolder);

                offset = new System.Windows.Point(CrosshairPos.X - pos.X * scale.X, CrosshairPos.Y - pos.Y * scale.Y);
                if (Math.Abs(offset.X) <= clickTargetRadius && Math.Abs(offset.Y) <= clickTargetRadius)
                    CrosshairPos = crosshairCenter;
            }
        }

        private void FrameHolder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                var pos = e.GetPosition(frameHolder);

                org_pos = CrosshairPos;
                offset = new System.Windows.Point(CrosshairPos.X - pos.X * scale.X, CrosshairPos.Y - pos.Y * scale.Y);

                if(Math.Abs(offset.X) <= clickTargetRadius && Math.Abs(offset.Y) <= clickTargetRadius) {
                    frameHolder.MouseMove += FrameHolder_MouseMove;
                    frameHolder.MouseLeftButtonUp += FrameHolder_MouseLeftButtonUp;
                    frameHolder.MouseLeave += FrameHolder_MouseLeave;
                }
            }
        }

        private void FrameHolder_MouseLeave(object sender, MouseEventArgs e)
        {
            CrosshairPos = org_pos;
            frameHolder.MouseMove -= FrameHolder_MouseMove;
            frameHolder.MouseLeftButtonUp -= FrameHolder_MouseLeftButtonUp;
            frameHolder.MouseLeave -= FrameHolder_MouseLeave;
        }

        private void FrameHolder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            frameHolder.MouseMove -= FrameHolder_MouseMove;
            frameHolder.MouseLeftButtonUp -= FrameHolder_MouseLeftButtonUp;
            frameHolder.MouseLeave -= FrameHolder_MouseLeave;

            AppConfig.Settings.Camera.CrosshairPosX = CrosshairPos.X;
            AppConfig.Settings.Camera.CrosshairPosY = CrosshairPos.Y;
        }

        private void FrameHolder_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = e.GetPosition(frameHolder);
            CrosshairPos = new System.Windows.Point(pos.X * scale.X, pos.Y * scale.Y);
        }

        private void CameraControl_Loaded(object sender, RoutedEventArgs e)
        {
            if (!System.ComponentModel.DesignerProperties.GetIsInDesignMode(this))
                AppConfig.Settings.Camera.PropertyChanged += Base_PropertyChanged;

            pen = new System.Windows.Media.Pen(System.Windows.Media.Brushes.Red, 1);

            if (Cameras.Count > 0)
            {
                Camera = Cameras[0];
                string saved = AppConfig.Settings.Camera.SelectedCamera;
                if (saved != string.Empty)
                {
                    // Match the persisted DevicePath. Also migrate a value saved by the old
                    // AForge build (a DirectShow moniker string, which embeds the device path).
                    foreach (CameraDevice camera in Cameras)
                        if (camera.DevicePath == saved || (camera.DevicePath.Length > 0 && saved.Contains(camera.DevicePath)))
                            Camera = camera;
                }
                cbxCamera.SelectedItem = Camera;
            }
        }

        private void Base_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            switch(e.PropertyName)
            {
                case nameof(AppConfig.Settings.Camera.XOffset):
                    XOffset = (sender as CameraConfig).XOffset;
                    break;

                case nameof(AppConfig.Settings.Camera.YOffset):
                    YOffset = (sender as CameraConfig).YOffset;
                    break;

                case nameof(AppConfig.Settings.Camera.MoveMode):
                    Mode = (sender as CameraConfig).MoveMode;
                    break;
            }
        }

        public static readonly DependencyProperty IsMoveEnabledProperty = DependencyProperty.Register(nameof(IsMoveEnabled), typeof(bool), typeof(CameraControl), new PropertyMetadata(false));
        public bool IsMoveEnabled
        {
            get { return (bool)GetValue(IsMoveEnabledProperty); }
            set { SetValue(IsMoveEnabledProperty, value); }
        }

        public static readonly DependencyProperty GuideScaleProperty = DependencyProperty.Register(nameof(GuideScale), typeof(int), typeof(CameraControl), new PropertyMetadata(10, new PropertyChangedCallback(OnGuideScaleChanged)));
        public int GuideScale
        {
            get { return (int)GetValue(GuideScaleProperty); }
            set { SetValue(GuideScaleProperty, value); }
        }
        private static void OnGuideScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            AppConfig.Settings.Camera.GuideScale = (int)e.NewValue;
        }

        public static readonly DependencyProperty MoveCameraToSpindlePositionProperty = DependencyProperty.Register(nameof(MoveCameraToSpindlePosition), typeof(bool), typeof(CameraControl), new PropertyMetadata(false));
        public bool MoveCameraToSpindlePosition
        {
            get { return (bool)GetValue(MoveCameraToSpindlePositionProperty); }
            set { SetValue(MoveCameraToSpindlePositionProperty, value); }
        }

        public System.Windows.Point CrosshairPos { get; set; } = crosshairCenter;

        public GrblViewModel grbl {  get { return Grbl.GrblViewModel;  } }

        public double XOffset
        {
            get { return _xOffset; }
            set { _xOffset = value; IsMoveEnabled = _xOffset != 0d || _yOffset != 0d; }
        }
        public double YOffset
        {
            get { return _yOffset; }
            set { _yOffset = value; IsMoveEnabled = _xOffset != 0d || _yOffset != 0d; }
        }
        public CameraMoveMode Mode { get; set; } = CameraMoveMode.BothAxes;
        public bool HasCamera { get { return Cameras.Count > 0; } }
        public bool IsCameraOpen { get { return capture != null; } }
        public List<CameraDevice> Cameras { get; private set; } = EnumerateCameras();
        public CameraDevice Camera { get; private set; }

        /// <summary>
        /// A connected video capture device. Index is the OpenCvSharp/DirectShow capture
        /// ordinal; DevicePath is a stable identifier persisted as the selected camera.
        /// </summary>
        public class CameraDevice
        {
            public int Index { get; set; }
            public string Name { get; set; }
            public string DevicePath { get; set; }
        }

        private static List<CameraDevice> EnumerateCameras()
        {
            var cameras = new List<CameraDevice>();

            try
            {
                var devices = DirectShowLib.DsDevice.GetDevicesOfCat(DirectShowLib.FilterCategory.VideoInputDevice);
                for (int i = 0; i < devices.Length; i++)
                    cameras.Add(new CameraDevice { Index = i, Name = devices[i].Name, DevicePath = devices[i].DevicePath });
            }
            catch
            {
            }

            return cameras;
        }

        public bool OpenVideoSource(CameraDevice camera)
        {
            CloseCurrentVideoSource();

            if (camera != null)
            {
                capture = new OpenCvSharp.VideoCapture(camera.Index, OpenCvSharp.VideoCaptureAPIs.DSHOW);

                // Keep the 640x480 frame size the crosshair geometry is calibrated for.
                capture.Set(OpenCvSharp.VideoCaptureProperties.FrameWidth, 640);
                capture.Set(OpenCvSharp.VideoCaptureProperties.FrameHeight, 480);

                if (capture.IsOpened())
                {
                    grabbing = true;
                    grabThread = new Thread(GrabLoop) { IsBackground = true };
                    grabThread.Start();
                }
                else
                {
                    capture.Dispose();
                    capture = null;
                }
            }

            return capture != null && capture.IsOpened();
        }

        public bool OpenVideoSource()
        {
            return IsCameraOpen || OpenVideoSource(Camera);
        }

        public void CloseCurrentVideoSource()
        {
            grabbing = false;

            Thread t = grabThread;
            grabThread = null;

            if (t != null)
            {
                // GrabLoop owns the capture's lifetime and disposes it as it exits, so the closing
                // thread must NOT dispose it here — if a frame Read blocks past the join timeout,
                // disposing under it would be a use-after-dispose. Just drop our reference.
                t.Join(2000);
                capture = null;
            }
            else if (capture != null)
            {
                try { capture.Release(); } catch { }
                try { capture.Dispose(); } catch { }
                capture = null;
            }
        }

        private void GrabLoop()
        {
            // Own a local reference so a concurrent Close()/reopen nulling the field can't make us
            // dispose or read the wrong (or a freed) capture.
            OpenCvSharp.VideoCapture cap = capture;

            using (var frame = new OpenCvSharp.Mat())
            {
                while (grabbing && cap != null)
                {
                    try
                    {
                        if (cap.Read(frame) && !frame.Empty())
                        {
                            var bmp = OpenCvSharp.WpfExtensions.BitmapSourceConverter.ToBitmapSource(frame);
                            bmp.Freeze();
                            Dispatcher.BeginInvoke(new ThreadStart(delegate { Overlay(bmp); }));
                        }
                        else
                            Thread.Sleep(10);
                    }
                    catch
                    {
                        break;
                    }
                }
            }

            try { cap?.Release(); } catch { }
            try { cap?.Dispose(); } catch { }
        }

        public void Overlay (BitmapSource bmp)
        {
            if (overlay == null)
            {
                overlay = new RenderTargetBitmap(bmp.PixelWidth, bmp.PixelHeight, bmp.DpiX, bmp.DpiY, PixelFormats.Pbgra32);
                visual = new DrawingVisual();
                frameHolder.Source = overlay;
            }
            else using (var r = visual.RenderOpen())
            {
                r.DrawImage(bmp, new Rect(0, 0, bmp.Width, bmp.Height));
                r.DrawLine(pen, new System.Windows.Point(0, CrosshairPos.Y), new System.Windows.Point(bmp.Width, CrosshairPos.Y));
                r.DrawLine(pen, new System.Windows.Point(CrosshairPos.X, 0), new System.Windows.Point(CrosshairPos.X, bmp.Height));
                r.DrawEllipse(null, pen, CrosshairPos, bmp.Height * GuideScale / 200d, bmp.Height * GuideScale / 200d);
            }
            overlay.Render(visual);
        }

        private void sldcircle_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
         //   AppConfig.Settings.Camera.GuideScale = (int)sldcircle.Value;
        }

        private void btnMove_Click(object sender, RoutedEventArgs e)
        {
            if (!AppConfig.Settings.Camera.ConfirmMove || MessageBox.Show(UIUtils.TryFindParent<Window>(this), (string)FindResource(MoveCameraToSpindlePosition ? "MoveCameraTo" : "MoveSpindleTo"), "ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                if (MoveCameraToSpindlePosition)
                    MoveOffset?.Invoke(Mode, -XOffset, -YOffset);
                else
                    MoveOffset?.Invoke(Mode, XOffset, YOffset);

                if (AppConfig.Settings.Camera.InitialMoveToSpindle)
                    MoveCameraToSpindlePosition = !MoveCameraToSpindlePosition;
            }
        }

        private void btnPublish_Click(object sender, RoutedEventArgs e)
        {
            Position pos = new Position(Grbl.GrblViewModel.MachinePosition, Grbl.GrblViewModel.UnitFactor);

            pos.X += XOffset;
            pos.Y += YOffset;

            Grbl.GrblViewModel.CameraProbed(pos);
        }

        private void cbxCamera_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if(((ComboBox)sender).IsDropDownOpen && e.AddedItems.Count == 1)
            {
                CloseCurrentVideoSource();
                OpenVideoSource(e.AddedItems[0] as CameraDevice);
                AppConfig.Settings.Camera.SelectedCamera = (e.AddedItems[0] as CameraDevice).DevicePath;
                AppConfig.Settings.Save();
            }
        }
    }
}
