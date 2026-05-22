using System;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;

namespace ALADIN
{
    internal static class RibbonIconLoader
    {
        public static BitmapImage LoadPng(string fileName)
        {
            string assemblyFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
                ?? throw new InvalidOperationException("Assembly directory was not found.");

            string assetPath = Path.Combine(assemblyFolder, "Assets", fileName);
            if (!File.Exists(assetPath))
            {
                throw new FileNotFoundException("Ribbon icon file was not found.", assetPath);
            }

            BitmapImage image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(assetPath, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
