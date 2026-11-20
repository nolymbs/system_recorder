using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MouseAndKeyCounter.Services
{
    public static class AppIconHelper
    {
        private static Icon _cachedIcon;
        private static ImageSource _cachedImageSource;
        private static readonly object _lock = new object();

        /// <summary>
        /// Retrieves the application Icon from embedded assembly resources.
        /// The returned Icon instance is kept alive and cached so its Win32 HICON handle remains valid for WM_SETICON.
        /// </summary>
        public static Icon GetAppIcon()
        {
            lock (_lock)
            {
                if (_cachedIcon != null) return _cachedIcon;

                // 1. Try relative component resource stream
                try
                {
                    var uri = new Uri("/SystemRecorder;component/Resources/app.ico", UriKind.Relative);
                    var sri = Application.GetResourceStream(uri);
                    if (sri != null && sri.Stream != null)
                    {
                        _cachedIcon = new Icon(sri.Stream);
                        return _cachedIcon;
                    }
                }
                catch { }

                // 2. Try pack URI
                try
                {
                    var uri = new Uri("pack://application:,,,/SystemRecorder;component/Resources/app.ico", UriKind.RelativeOrAbsolute);
                    var sri = Application.GetResourceStream(uri);
                    if (sri != null && sri.Stream != null)
                    {
                        _cachedIcon = new Icon(sri.Stream);
                        return _cachedIcon;
                    }
                }
                catch { }

                // 3. Fallback: Parse assembly g.resources directly
                try
                {
                    Assembly asm = typeof(AppIconHelper).Assembly;
                    foreach (string resName in asm.GetManifestResourceNames())
                    {
                        if (resName.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
                        {
                            using (Stream s = asm.GetManifestResourceStream(resName))
                            {
                                if (s != null)
                                {
                                    using (ResourceReader rr = new ResourceReader(s))
                                    {
                                        string resType;
                                        byte[] data;
                                        rr.GetResourceData("resources/app.ico", out resType, out data);
                                        if (data != null && data.Length > 4)
                                        {
                                            MemoryStream ms = new MemoryStream(data, 4, data.Length - 4);
                                            _cachedIcon = new Icon(ms);
                                            return _cachedIcon;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }

                return null;
            }
        }

        /// <summary>
        /// Retrieves the WPF ImageSource for Window.Icon.
        /// </summary>
        public static ImageSource GetAppImageSource()
        {
            lock (_lock)
            {
                if (_cachedImageSource != null) return _cachedImageSource;

                // 1. Try BitmapFrame from component pack URI
                try
                {
                    var uri = new Uri("pack://application:,,,/SystemRecorder;component/Resources/app.ico", UriKind.RelativeOrAbsolute);
                    _cachedImageSource = BitmapFrame.Create(uri);
                    return _cachedImageSource;
                }
                catch { }

                // 2. Load from GetAppIcon()
                try
                {
                    Icon ico = GetAppIcon();
                    if (ico != null)
                    {
                        using (MemoryStream ms = new MemoryStream())
                        {
                            ico.Save(ms);
                            ms.Position = 0;
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.EndInit();
                            bmp.Freeze();
                            _cachedImageSource = bmp;
                            return _cachedImageSource;
                        }
                    }
                }
                catch { }

                return null;
            }
        }
    }
}
