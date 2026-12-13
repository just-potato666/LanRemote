using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using LanRemote.Services;

namespace LanRemote;

public partial class ReceiveFolderWindow : Window, IComponentConnector
{
	private string? _currentDirectory;

	public string? SelectedDirectory { get; private set; }

	public ReceiveFolderWindow(bool paste)
	{
		InitializeComponent();
		if (paste)
		{
			HintText.Text = "无法确定当前粘贴位置。请选择远程电脑上的目标文件夹。";
		}
		ChangeDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Personal));
	}

	private void ChangeDirectory(string? path)
	{
		try
		{
			if (path == null)
			{
				_currentDirectory = null;
				FolderList.ItemsSource = (from drive in DriveInfo.GetDrives().Where((DriveInfo drive) =>
					{
						DriveType driveType = drive.DriveType;
						return (uint)(driveType - 2) <= 1u && drive.IsReady;
					})
					select drive.RootDirectory).ToArray();
			}
			else
			{
				string text = SessionFileDestination.ValidateLocalDirectory(path);
				if (text == null)
				{
					throw new IOException("这个文件夹不可用。请选择本机磁盘上的有效文件夹。");
				}
				DirectoryInfo[] itemsSource = (from folder in new DirectoryInfo(text).EnumerateDirectories()
					where (folder.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0
					select folder).OrderBy((DirectoryInfo folder) => folder.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
				_currentDirectory = text;
				FolderList.ItemsSource = itemsSource;
			}
			AddressBox.Text = _currentDirectory ?? "";
			CurrentFolderText.Text = _currentDirectory ?? "此电脑";
			UpButton.IsEnabled = _currentDirectory != null;
			ConfirmButton.IsEnabled = _currentDirectory != null;
			ErrorText.Text = "";
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) ? true : false)
		{
			if (_currentDirectory == null && path != null)
			{
				ChangeDirectory(null);
			}
			ErrorText.Text = ex.Message;
		}
	}

	private void FolderList_DoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (FolderList.SelectedItem is DirectoryInfo directoryInfo)
		{
			ChangeDirectory(directoryInfo.FullName);
		}
	}

	private void FolderList_KeyDown(object sender, KeyEventArgs e)
	{
		//IL_0001: Unknown result type (might be due to invalid IL or missing references)
		//IL_0007: Invalid comparison between Unknown and I4
		if ((int)e.Key == 6 && FolderList.SelectedItem is DirectoryInfo directoryInfo)
		{
			ChangeDirectory(directoryInfo.FullName);
			e.Handled = true;
		}
	}

	private void AddressBox_KeyDown(object sender, KeyEventArgs e)
	{
		//IL_0001: Unknown result type (might be due to invalid IL or missing references)
		//IL_0007: Invalid comparison between Unknown and I4
		if ((int)e.Key == 6)
		{
			ChangeDirectory(string.IsNullOrWhiteSpace(AddressBox.Text) ? null : AddressBox.Text.Trim());
			e.Handled = true;
		}
	}

	private void Up_Click(object sender, RoutedEventArgs e)
	{
		ChangeDirectory((_currentDirectory == null) ? null : Directory.GetParent(_currentDirectory)?.FullName);
	}

	private void Drives_Click(object sender, RoutedEventArgs e)
	{
		ChangeDirectory(null);
	}

	private void Confirm_Click(object sender, RoutedEventArgs e)
	{
		if (_currentDirectory != null)
		{
			SelectedDirectory = _currentDirectory;
			Close();
		}
	}

	private void Cancel_Click(object sender, RoutedEventArgs e)
	{
		Close();
	}
}
