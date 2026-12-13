// LeoniX installer and uninstaller. Built by build.ps1 with the C# compiler that ships with Windows
// (so: C# 5 only). With the embedded payload.zip it installs; without it, it is Uninstall.exe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

[assembly: AssemblyTitle("LeoniX Setup")]
[assembly: AssemblyProduct("LeoniX")]
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyInformationalVersion("0.1B")]

static class Setup
{
    const string Version = "0.1B";
    const string FileList = "install-files.txt";
    const string RegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeoniX";

    static bool Installing { get { return Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") != null; } }
    static string OwnFolder { get { return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location); } }
    static string StartShortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LeoniX.lnk"); } }
    static string DesktopShortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LeoniX.lnk"); } }

    static string DefaultFolder()
    {
        // An update goes where the program already is.
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryKey)) {
            var previous = key == null ? null : key.GetValue("InstallLocation") as string;
            if (!string.IsNullOrEmpty(previous) && Directory.Exists(previous)) return previous;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LeoniX");
    }

    [STAThread]
    static int Main(string[] args)
    {
        var silent = args.Contains("/silent");
        var folderArgument = args.FirstOrDefault(a => a.StartsWith("/dir="));
        try {
            if (silent) {
                if (Installing) Install(TargetFolder(folderArgument == null ? DefaultFolder() : folderArgument.Substring(5)), !args.Contains("/nodesktop"), delegate { });
                else Uninstall(OwnFolder, args.Contains("/purge"));
                return 0;
            }
            var app = new Application();
            app.Run(BuildWindow());
            return 0;
        } catch (Exception error) {
            if (silent) Console.Error.WriteLine(error);
            else MessageBox.Show(error.Message, "LeoniX Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    // A folder that already holds other things gets its own LeoniX subfolder.
    static string TargetFolder(string chosen)
    {
        var folder = Path.GetFullPath(chosen.Trim().Trim('"'));
        // Settings left behind by an uninstall also count as ours, so a reinstall finds them.
        var ours = File.Exists(Path.Combine(folder, "LeoniX.exe")) || File.Exists(Path.Combine(folder, "data", "settings.json"));
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any() && !ours)
            folder = Path.Combine(folder, "LeoniX");
        return folder;
    }

    static bool IsRunning(string folder)
    {
        var exe = Path.Combine(folder, "LeoniX.exe");
        foreach (var process in Process.GetProcessesByName("LeoniX")) {
            try {
                if (string.Equals(process.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true;
            } catch (System.ComponentModel.Win32Exception) { } catch (InvalidOperationException) { }
        }
        return false;
    }

    static void Install(string folder, bool desktop, Action<double> progress)
    {
        if (IsRunning(folder)) throw new InvalidOperationException("LeoniX is open. Close it and press Install again.");
        Directory.CreateDirectory(folder);
        var root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        var written = new List<string>();
        long size = 0;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read)) {
            var done = 0;
            foreach (var entry in zip.Entries) {
                done++;
                if (entry.Name.Length == 0) continue;
                var relative = entry.FullName.Replace('/', '\\');
                var target = Path.GetFullPath(Path.Combine(root, relative));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Damaged installer.");
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                entry.ExtractToFile(target, true);
                written.Add(relative);
                size += entry.Length;
                progress((double)done / zip.Entries.Count);
            }
        }
        File.WriteAllLines(Path.Combine(folder, FileList), written);

        var exe = Path.Combine(folder, "LeoniX.exe");
        Shortcut(StartShortcut, exe);
        if (desktop) Shortcut(DesktopShortcut, exe);

        var uninstall = "\"" + Path.Combine(folder, "Uninstall.exe") + "\"";
        using (var key = Registry.CurrentUser.CreateSubKey(RegistryKey)) {
            key.SetValue("DisplayName", "LeoniX");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("DisplayIcon", exe);
            key.SetValue("Publisher", "LeoniX");
            key.SetValue("InstallLocation", folder);
            key.SetValue("UninstallString", uninstall);
            key.SetValue("QuietUninstallString", uninstall + " /silent");
            key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    static void Shortcut(string link, string exe)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic shortcut = shell.CreateShortcut(link);
        shortcut.TargetPath = exe;
        shortcut.WorkingDirectory = Path.GetDirectoryName(exe);
        shortcut.Description = "LeoniX Multiplayer";
        shortcut.Save();
    }

    static string ShortcutTarget(string link)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        return (string)shell.CreateShortcut(link).TargetPath;
    }

    // Removes only what the installer put there; settings stay unless the player asks.
    static void Uninstall(string folder, bool purge)
    {
        var list = Path.Combine(folder, FileList);
        if (!File.Exists(list)) throw new InvalidOperationException("LeoniX is not installed in this folder.");
        if (IsRunning(folder)) throw new InvalidOperationException("LeoniX is open. Close it and try again.");
        var self = Assembly.GetExecutingAssembly().Location;
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in File.ReadAllLines(list)) {
            var file = Path.Combine(folder, relative);
            for (var parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                directories.Add(Path.Combine(folder, parent));
            if (!string.Equals(file, self, StringComparison.OrdinalIgnoreCase) && File.Exists(file)) File.Delete(file);
        }
        File.Delete(list);
        var data = Path.Combine(folder, "data");
        if (purge && Directory.Exists(data)) Directory.Delete(data, true);
        foreach (var directory in directories.OrderByDescending(d => d.Length))
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);

        var exe = Path.Combine(folder, "LeoniX.exe");
        foreach (var link in new[] {StartShortcut, DesktopShortcut})
            if (File.Exists(link) && string.Equals(ShortcutTarget(link), exe, StringComparison.OrdinalIgnoreCase)) File.Delete(link);
        Registry.CurrentUser.DeleteSubKeyTree(RegistryKey, false);

        // A running program cannot delete itself: a hidden command does it a moment later.
        Process.Start(new ProcessStartInfo("cmd.exe", "/c \"ping 127.0.0.1 -n 3 >nul & del /f /q \"" + self + "\" & rmdir \"" + folder + "\"\"") {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath()
        });
    }

    static Window BuildWindow()
    {
        Window window;
        using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(SetupXaml.Text)))
            window = (Window)XamlReader.Load(stream);
        var logo = new BitmapImage();
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png")) {
            logo.BeginInit(); logo.CacheOption = BitmapCacheOption.OnLoad; logo.StreamSource = stream; logo.EndInit();
        }
        ((Image)window.FindName("Logo")).Source = logo;
        window.Icon = logo;

        var title = (TextBlock)window.FindName("Heading");
        var subtitle = (TextBlock)window.FindName("Subtitle");
        var options = (FrameworkElement)window.FindName("Options");
        var folderBox = (TextBox)window.FindName("Folder");
        var browse = (Button)window.FindName("Browse");
        var desktop = (CheckBox)window.FindName("Desktop");
        var purge = (CheckBox)window.FindName("Purge");
        var launch = (CheckBox)window.FindName("Launch");
        var bar = (ProgressBar)window.FindName("Progress");
        var primary = (Button)window.FindName("Primary");
        var close = (Button)window.FindName("Close");

        window.MouseLeftButtonDown += delegate { window.DragMove(); };
        var busy = false;
        var finished = false;
        close.Click += delegate { window.Close(); };
        window.Closing += (sender, e) => { e.Cancel = busy; };

        var installing = Installing;
        if (installing) {
            folderBox.Text = DefaultFolder();
            browse.Click += delegate {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog()) {
                    dialog.Description = "Where to install LeoniX";
                    if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) folderBox.Text = Path.Combine(dialog.SelectedPath, "LeoniX");
                }
            };
        } else {
            title.Text = "Uninstall LeoniX";
            subtitle.Text = "The launcher will be removed from this computer.";
            options.Visibility = Visibility.Collapsed;
            purge.Visibility = Visibility.Visible;
            primary.Content = "Uninstall";
        }

        var installedTo = "";
        primary.Click += async delegate {
            if (finished) {
                if (installing && launch.IsChecked == true) Process.Start(new ProcessStartInfo(Path.Combine(installedTo, "LeoniX.exe")) {WorkingDirectory = installedTo, UseShellExecute = true});
                window.Close();
                return;
            }
            busy = true; primary.IsEnabled = false; close.IsEnabled = false;
            try {
                if (installing) {
                    var folder = TargetFolder(folderBox.Text);
                    var withDesktop = desktop.IsChecked == true;
                    options.Visibility = Visibility.Collapsed; bar.Visibility = Visibility.Visible;
                    title.Text = "Installing…"; subtitle.Text = folder;
                    var last = 0.0;
                    // Shortcuts need a single-threaded apartment, so the work runs on its own STA thread.
                    await OnStaThread(delegate {
                        Install(folder, withDesktop, value => {
                            if (value - last < .01 && value < 1) return;
                            last = value;
                            window.Dispatcher.BeginInvoke(new Action(() => bar.Value = value));
                        });
                    });
                    installedTo = folder;
                    bar.Visibility = Visibility.Collapsed; launch.Visibility = Visibility.Visible;
                    title.Text = "All done!"; subtitle.Text = "LeoniX " + Version + " is installed.";
                    primary.Content = "Finish";
                } else {
                    var delete = purge.IsChecked == true;
                    await OnStaThread(delegate { Uninstall(OwnFolder, delete); });
                    purge.Visibility = Visibility.Collapsed;
                    title.Text = "LeoniX was removed"; subtitle.Text = "";
                    primary.Content = "Close";
                }
                finished = true;
            } catch (Exception error) {
                bar.Visibility = Visibility.Collapsed;
                if (installing) {options.Visibility = Visibility.Visible; title.Text = "Install LeoniX";}
                subtitle.Text = error.Message;
            }
            busy = false; primary.IsEnabled = true; close.IsEnabled = true;
        };
        return window;
    }

    static Task OnStaThread(Action work)
    {
        var result = new TaskCompletionSource<bool>();
        var thread = new System.Threading.Thread(() => {
            try {work(); result.SetResult(true);}
            catch (Exception error) {result.SetException(error);}
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}

// The installer window.
static class SetupXaml
{
    public const string Text = @"<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
        Title=""LeoniX Setup"" Width=""640"" Height=""480"" WindowStartupLocation=""CenterScreen""
        WindowStyle=""None"" ResizeMode=""NoResize"" Background=""#0D0917"" Foreground=""#F4EEFB""
        FontFamily=""Segoe UI"" FontSize=""13"" UseLayoutRounding=""True"">
  <Window.Resources>
    <LinearGradientBrush x:Key=""Sunset"" StartPoint=""0,0"" EndPoint=""1,0"">
      <GradientStop Color=""#FF3E8C"" Offset=""0""/>
      <GradientStop Color=""#FF9C3C"" Offset=""1""/>
    </LinearGradientBrush>
    <Style TargetType=""Button"">
      <Setter Property=""Foreground"" Value=""#F4EEFB""/>
      <Setter Property=""Background"" Value=""#17122B""/>
      <Setter Property=""BorderBrush"" Value=""#3A3160""/>
      <Setter Property=""Cursor"" Value=""Hand""/>
      <Setter Property=""Template"">
        <Setter.Value>
          <ControlTemplate TargetType=""Button"">
            <Border x:Name=""Face"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""1"" CornerRadius=""17"" Padding=""{TemplateBinding Padding}"">
              <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property=""IsMouseOver"" Value=""True""><Setter TargetName=""Face"" Property=""Opacity"" Value=""0.85""/></Trigger>
              <Trigger Property=""IsEnabled"" Value=""False""><Setter TargetName=""Face"" Property=""Opacity"" Value=""0.4""/></Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style TargetType=""CheckBox"">
      <Setter Property=""Foreground"" Value=""#D8D0EA""/>
      <Setter Property=""Cursor"" Value=""Hand""/>
      <Setter Property=""HorizontalAlignment"" Value=""Center""/>
      <Setter Property=""Template"">
        <Setter.Value>
          <ControlTemplate TargetType=""CheckBox"">
            <StackPanel Orientation=""Horizontal"" Background=""Transparent"">
              <Border x:Name=""Box"" Width=""18"" Height=""18"" CornerRadius=""5"" Background=""#17122B"" BorderBrush=""#5A4E85"" BorderThickness=""1"">
                <Path x:Name=""Tick"" Data=""M 3,8 L 7,12 L 13,4"" Stroke=""White"" StrokeThickness=""2"" Visibility=""Collapsed""/>
              </Border>
              <ContentPresenter Margin=""9,0,0,0"" VerticalAlignment=""Center""/>
            </StackPanel>
            <ControlTemplate.Triggers>
              <Trigger Property=""IsChecked"" Value=""True"">
                <Setter TargetName=""Tick"" Property=""Visibility"" Value=""Visible""/>
                <Setter TargetName=""Box"" Property=""Background"" Value=""#FF3E8C""/>
                <Setter TargetName=""Box"" Property=""BorderBrush"" Value=""#FF3E8C""/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Window.Resources>
  <Border BorderBrush=""#2E2750"" BorderThickness=""1"">
    <Grid>
      <Grid.RowDefinitions><RowDefinition Height=""200""/><RowDefinition Height=""*""/></Grid.RowDefinitions>

      <!-- Sunset banner -->
      <Grid ClipToBounds=""True"">
        <Grid.Background>
          <LinearGradientBrush StartPoint=""0,0"" EndPoint=""0,1"">
            <GradientStop Color=""#1B1038"" Offset=""0""/>
            <GradientStop Color=""#4A1D5C"" Offset=""0.7""/>
            <GradientStop Color=""#8A2D63"" Offset=""1""/>
          </LinearGradientBrush>
        </Grid.Background>
        <Canvas Width=""638"" Height=""200"">
          <Ellipse Canvas.Left=""199"" Canvas.Top=""52"" Width=""240"" Height=""240"" Opacity=""0.55"">
            <Ellipse.Fill>
              <LinearGradientBrush StartPoint=""0,0"" EndPoint=""0,1"">
                <GradientStop Color=""#FFC35A"" Offset=""0""/>
                <GradientStop Color=""#FF3E8C"" Offset=""0.65""/>
              </LinearGradientBrush>
            </Ellipse.Fill>
          </Ellipse>
          <Rectangle Canvas.Top=""132"" Width=""638"" Height=""3"" Fill=""#4A1D5C""/>
          <Rectangle Canvas.Top=""148"" Width=""638"" Height=""5"" Fill=""#5C225E""/>
          <Rectangle Canvas.Top=""165"" Width=""638"" Height=""7"" Fill=""#6E2760""/>
          <!-- Palms -->
          <Path Fill=""#120A22"" Data=""M 62,200 C 70,150 76,115 92,86 L 99,89 C 84,120 80,155 76,200 Z""/>
          <Path Fill=""#120A22"" Data=""M 95,88 C 70,66 44,68 26,88 C 50,80 72,82 95,92 Z M 95,88 C 82,56 58,46 36,50 C 62,58 80,72 93,92 Z M 95,88 C 104,54 128,46 150,54 C 124,60 108,72 98,92 Z M 95,88 C 120,68 148,74 162,96 C 138,84 118,84 97,92 Z M 95,88 C 108,96 118,112 118,130 C 108,112 100,102 92,94 Z""/>
          <Path Fill=""#120A22"" Data=""M 578,200 C 570,160 562,130 544,106 L 538,109 C 554,136 560,164 564,200 Z""/>
          <Path Fill=""#120A22"" Data=""M 541,108 C 562,86 590,88 608,106 C 584,100 562,102 541,112 Z M 541,108 C 550,78 574,68 596,72 C 572,80 556,94 543,112 Z M 541,108 C 532,76 508,68 486,76 C 512,82 528,92 538,112 Z M 541,108 C 516,90 490,96 476,116 C 498,106 518,104 539,112 Z""/>
        </Canvas>
        <StackPanel HorizontalAlignment=""Center"" VerticalAlignment=""Center"">
          <Image x:Name=""Logo"" Width=""70"" Height=""70""/>
          <TextBlock Text=""LeoniX"" FontSize=""40"" FontWeight=""Bold"" HorizontalAlignment=""Center"" Foreground=""White"" Margin=""0,4,0,0"">
            <TextBlock.Effect><DropShadowEffect Color=""#1A0B2E"" BlurRadius=""12"" ShadowDepth=""3""/></TextBlock.Effect>
          </TextBlock>
          <TextBlock Text=""MULTIPLAYER  ·  0.1B"" FontSize=""12"" FontWeight=""SemiBold"" HorizontalAlignment=""Center"" Foreground=""#FFE3C2""/>
        </StackPanel>
      </Grid>

      <Grid Grid.Row=""1"" Margin=""56,20,56,24"">
        <Grid.RowDefinitions><RowDefinition Height=""Auto""/><RowDefinition Height=""*""/><RowDefinition Height=""Auto""/></Grid.RowDefinitions>
        <StackPanel>
          <TextBlock x:Name=""Heading"" Text=""Install LeoniX"" FontSize=""22"" FontWeight=""SemiBold"" HorizontalAlignment=""Center""/>
          <TextBlock x:Name=""Subtitle"" Text=""Launcher and multiplayer in one click."" Foreground=""#A99FC4"" HorizontalAlignment=""Center"" TextAlignment=""Center"" TextWrapping=""Wrap"" Margin=""0,3,0,0""/>
        </StackPanel>
        <Grid Grid.Row=""1"" VerticalAlignment=""Center"">
          <StackPanel x:Name=""Options"">
            <DockPanel>
              <Button x:Name=""Browse"" DockPanel.Dock=""Right"" Content=""Browse"" Padding=""18,7"" Margin=""8,0,0,0""/>
              <Border Background=""#17122B"" BorderBrush=""#3A3160"" BorderThickness=""1"" CornerRadius=""17"" Padding=""14,0"">
                <TextBox x:Name=""Folder"" Background=""Transparent"" BorderThickness=""0"" Foreground=""#F4EEFB"" CaretBrush=""White"" VerticalContentAlignment=""Center"" Height=""32""/>
              </Border>
            </DockPanel>
            <CheckBox x:Name=""Desktop"" Content=""Create a desktop shortcut"" IsChecked=""True"" Margin=""0,16,0,0""/>
          </StackPanel>
          <ProgressBar x:Name=""Progress"" Visibility=""Collapsed"" Height=""10"" Minimum=""0"" Maximum=""1"">
            <ProgressBar.Template>
              <ControlTemplate TargetType=""ProgressBar"">
                <Grid>
                  <Border x:Name=""PART_Track"" Background=""#17122B"" CornerRadius=""5""/>
                  <Border x:Name=""PART_Indicator"" Background=""{StaticResource Sunset}"" CornerRadius=""5"" HorizontalAlignment=""Left""/>
                </Grid>
              </ControlTemplate>
            </ProgressBar.Template>
          </ProgressBar>
          <CheckBox x:Name=""Launch"" Visibility=""Collapsed"" Content=""Open LeoniX now"" IsChecked=""True""/>
          <CheckBox x:Name=""Purge"" Visibility=""Collapsed"" Content=""Also delete my settings""/>
        </Grid>
        <Button x:Name=""Primary"" Grid.Row=""2"" Content=""Install"" IsDefault=""True"" Width=""220"" Height=""42"" FontSize=""15"" FontWeight=""SemiBold"" Foreground=""White"" BorderBrush=""Transparent"" Background=""{StaticResource Sunset}""/>
      </Grid>

      <Button x:Name=""Close"" Grid.RowSpan=""2"" Content=""✕"" Width=""34"" Height=""34"" HorizontalAlignment=""Right"" VerticalAlignment=""Top"" Margin=""8"" Background=""#33000000"" BorderBrush=""Transparent""/>
    </Grid>
  </Border>
</Window>";
}
