using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HD2ModelStudio.App.Views;

public partial class SearchableDropdown : UserControl
{
	private bool suppressTextSync;

	public SearchableDropdown()
	{
		InitializeComponent();
	}

	public static readonly DependencyProperty ItemsSourceProperty =
		DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(SearchableDropdown),
			new PropertyMetadata(null));

	public static readonly DependencyProperty SelectedItemProperty =
		DependencyProperty.Register(nameof(SelectedItem), typeof(object), typeof(SearchableDropdown),
			new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedItemChanged));

	public static readonly DependencyProperty DisplayMemberPathProperty =
		DependencyProperty.Register(nameof(DisplayMemberPath), typeof(string), typeof(SearchableDropdown),
			new PropertyMetadata("DisplayLabel"));

	public static readonly DependencyProperty SearchTextProperty =
		DependencyProperty.Register(nameof(SearchText), typeof(string), typeof(SearchableDropdown),
			new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

	public static readonly DependencyProperty PlaceholderTextProperty =
		DependencyProperty.Register(nameof(PlaceholderText), typeof(string), typeof(SearchableDropdown),
			new PropertyMetadata("输入关键词联想..."));

	public static readonly DependencyProperty SearchBoxToolTipProperty =
		DependencyProperty.Register(nameof(SearchBoxToolTip), typeof(string), typeof(SearchableDropdown),
			new PropertyMetadata(null));

	public static readonly DependencyProperty ToggleToolTipProperty =
		DependencyProperty.Register(nameof(ToggleToolTip), typeof(string), typeof(SearchableDropdown),
			new PropertyMetadata("展开全部"));

	public IEnumerable? ItemsSource
	{
		get => (IEnumerable?)GetValue(ItemsSourceProperty);
		set => SetValue(ItemsSourceProperty, value);
	}

	public object? SelectedItem
	{
		get => GetValue(SelectedItemProperty);
		set => SetValue(SelectedItemProperty, value);
	}

	public string DisplayMemberPath
	{
		get => (string)GetValue(DisplayMemberPathProperty);
		set => SetValue(DisplayMemberPathProperty, value);
	}

	public string SearchText
	{
		get => (string)GetValue(SearchTextProperty);
		set => SetValue(SearchTextProperty, value);
	}

	public string PlaceholderText
	{
		get => (string)GetValue(PlaceholderTextProperty);
		set => SetValue(PlaceholderTextProperty, value);
	}

	public string? SearchBoxToolTip
	{
		get => (string?)GetValue(SearchBoxToolTipProperty);
		set => SetValue(SearchBoxToolTipProperty, value);
	}

	public string ToggleToolTip
	{
		get => (string)GetValue(ToggleToolTipProperty);
		set => SetValue(ToggleToolTipProperty, value);
	}

	private static void OnSelectedItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is SearchableDropdown control)
			control.SyncTextFromSelectedItem();
	}

	private string GetDisplayText(object? item)
	{
		if (item is null)
			return "";
		var path = DisplayMemberPath;
		if (!string.IsNullOrWhiteSpace(path))
		{
			var prop = item.GetType().GetProperty(path);
			if (prop is not null)
				return prop.GetValue(item)?.ToString() ?? "";
		}
		return item.ToString() ?? "";
	}

	private void SyncTextFromSelectedItem()
	{
		suppressTextSync = true;
		try
		{
			InputBox.Text = GetDisplayText(SelectedItem);
		}
		finally
		{
			suppressTextSync = false;
		}
	}

	private void OnInputGotFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		InputBox.SelectAll();
		SearchText = "";
		if (SuggestList.Items.Count > 0)
			SuggestPopup.IsOpen = true;
	}

	private void OnInputLostFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		if (!SuggestList.IsKeyboardFocusWithin)
		{
			SuggestPopup.IsOpen = false;
			SyncTextFromSelectedItem();
		}
	}

	private void OnInputTextChanged(object sender, TextChangedEventArgs e)
	{
		if (suppressTextSync || !InputBox.IsKeyboardFocusWithin)
			return;
		SearchText = InputBox.Text;
		SuggestPopup.IsOpen = SuggestList.Items.Count > 0;
		if (SuggestList.Items.Count > 0)
			SuggestList.SelectedIndex = 0;
	}

	private void OnInputKeyDown(object sender, KeyEventArgs e)
	{
		if (!SuggestPopup.IsOpen)
			return;
		if (e.Key == Key.Down)
		{
			e.Handled = true;
			if (SuggestList.SelectedIndex < SuggestList.Items.Count - 1)
				SuggestList.SelectedIndex++;
			if (SuggestList.SelectedItem is not null)
				SuggestList.ScrollIntoView(SuggestList.SelectedItem);
		}
		else if (e.Key == Key.Up)
		{
			e.Handled = true;
			if (SuggestList.SelectedIndex > 0)
				SuggestList.SelectedIndex--;
			if (SuggestList.SelectedItem is not null)
				SuggestList.ScrollIntoView(SuggestList.SelectedItem);
		}
		else if (e.Key == Key.Enter && SuggestList.SelectedItem is not null)
		{
			e.Handled = true;
			CommitSelection(SuggestList.SelectedItem);
		}
		else if (e.Key == Key.Escape)
		{
			e.Handled = true;
			SuggestPopup.IsOpen = false;
			SyncTextFromSelectedItem();
		}
	}

	private void OnToggleClick(object sender, RoutedEventArgs e)
	{
		if (SuggestPopup.IsOpen)
		{
			SuggestPopup.IsOpen = false;
			return;
		}
		SearchText = "";
		SuggestPopup.IsOpen = SuggestList.Items.Count > 0;
		InputBox.Focus();
	}

	private void OnSuggestMouseUp(object sender, MouseButtonEventArgs e)
	{
		if (SuggestList.SelectedItem is not null)
			CommitSelection(SuggestList.SelectedItem);
	}

	private void CommitSelection(object chosen)
	{
		SelectedItem = chosen;
		SuggestPopup.IsOpen = false;
		SyncTextFromSelectedItem();
	}
}
