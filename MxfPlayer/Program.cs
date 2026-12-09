using MxfPlayer;
using System;
using System.Windows.Forms;

namespace MxfPlayer
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
    }
}