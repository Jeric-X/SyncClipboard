using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.AbstractClasses;
using SyncClipboard.Core.Interfaces;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace SyncClipboard.WinUI3.Views
{
    public sealed class TrayIconContextMenu : ContextMenuBase, IDisposable
    {
        private readonly TaskbarIcon _trayIcon;
        private readonly ILogger _logger;
        // Keep a hidden sizing item at the end so it never counts as a menu command.
        private readonly MenuFlyoutSeparator _separator = new() { MinWidth = 200, Visibility = Visibility.Collapsed };
        private IList<MenuFlyoutItemBase> _items;

        # region H.NotifyIcon.TaskbarIcon反射信息

        private static readonly PropertyInfo _pInfoContextMenuFlyout;
        private static readonly PropertyInfo _pInfoIsContextMenuVisible;
        private static readonly PropertyInfo _pInfoContextMenuWindowHandle;

        private MenuFlyout? _menuFlyout;
        private nint _handle;

        private void InsertItem(ushort index, MenuFlyoutItemBase flyoutItemBase)
        {
            if (_menuFlyout is not null)
                PrepareItemForSecondWindow(flyoutItemBase);
            _items.Insert(index, flyoutItemBase);
        }

        private void PrepareItemForSecondWindow(MenuFlyoutItemBase flyoutItemBase)
        {
            if (flyoutItemBase is not MenuFlyoutSeparator)
            {
                flyoutItemBase.Height = 32;
                flyoutItemBase.Padding = new Thickness(11, 0, 11, 0);
            }

            flyoutItemBase.Tapped += (_, _) =>
            {
                _pInfoIsContextMenuVisible.SetValue(_trayIcon, false);
                _menuFlyout?.Hide();
                _ = WindowUtilities.HideWindow(_handle);
            };
        }

        #endregion

        static TrayIconContextMenu()
        {
            #region 初始化H.NotifyIcon.TaskbarIcon反射信息
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;

            if (typeof(TaskbarIcon).GetProperty("ContextMenuFlyout", flags) is PropertyInfo pInfoContextMenuFlyout &&
                 typeof(TaskbarIcon).GetProperty("IsContextMenuVisible", flags) is PropertyInfo pInfoIsContextMenuVisible &&
                 typeof(TaskbarIcon).GetProperty("ContextMenuWindowHandle", flags) is PropertyInfo pInfoContextMenuWindowHandle)
            {
                _pInfoContextMenuFlyout = pInfoContextMenuFlyout;
                _pInfoIsContextMenuVisible = pInfoIsContextMenuVisible;
                _pInfoContextMenuWindowHandle = pInfoContextMenuWindowHandle;
            }
            else
            {
                throw new MissingMemberException("Cannot get context menu properties of TaskbarIcon.");
            }
            # endregion
        }

        public TrayIconContextMenu(TaskbarIcon trayIcon, ILogger logger)
        {
            _trayIcon = trayIcon;
            _logger = logger;
            _items = [_separator];
            _trayIcon.ContextMenuMode = ContextMenuMode.SecondWindow;
            _trayIcon.TrayIcon.Created += OnTrayIconCreated;
            if (_trayIcon.IsCreated)
                InitializeMenu();
        }

        public void Dispose() => _trayIcon.TrayIcon.Created -= OnTrayIconCreated;

        private void OnTrayIconCreated(object? sender, EventArgs args) => InitializeMenu();

        private void InitializeMenu()
        {
            // Assigning ContextFlyout creates SecondWindow and requires a working Explorer shell.
            var source = new MenuFlyout { AreOpenCloseAnimationsEnabled = false };
            foreach (var item in _items)
                source.Items.Add(item);

            try
            {
                _trayIcon.ContextFlyout = source;
            }
            catch (NotImplementedException ex)
            {
                // Explorer can disappear between tray registration and IsShownInSwitchers.
                _logger.Write(nameof(TrayIconContextMenu), $"Will retry menu creation on the next tray registration. {ex}");
                return;
            }

            // H.NotifyIcon 2.4.1 copies the initial items into a separate flyout. Later inserts must target it.
            var handle = _pInfoContextMenuWindowHandle.GetValue(_trayIcon) as nint?;
            if (_pInfoContextMenuFlyout.GetValue(_trayIcon, null) is MenuFlyout menuFlyout && handle is not null)
            {
                _menuFlyout = menuFlyout;
                _handle = handle.Value;
                _items = menuFlyout.Items;
                _trayIcon.TrayIcon.Created -= OnTrayIconCreated;
            }
            else
            {
                _logger.Write(nameof(TrayIconContextMenu), "SecondWindow did not initialize. Waiting for the next tray registration.");
            }
        }

        private MenuFlyoutSeparator CreateSeparator()
        {
            _separator.Visibility = Visibility.Visible;
            _separator.Measure(new(10000.0, 10000.0));
            var size = _separator.DesiredSize;
            _separator.Visibility = Visibility.Collapsed;
            return new MenuFlyoutSeparator { Height = size.Height, MinWidth = size.Width };
        }

        protected override void InsertToggleMenuItem(int index, ToggleMenuItem menuitem)
        {
            ToggleMenuFlyoutItem flyoutItem = new()
            {
                Text = menuitem.Text,
                IsChecked = menuitem.Checked
            };
            menuitem.CheckedChanged += status => flyoutItem.IsChecked = status;

            if (menuitem.Action is not null)
            {
                flyoutItem.Command = new RelayCommand(menuitem.Action);
            }
            InsertItem((ushort)index, flyoutItem);
        }

        protected override void InsertMenuItem(int index, MenuItem menuitem)
        {
            MenuFlyoutItem flyoutItem = new()
            {
                Text = menuitem.Text,
            };

            if (menuitem.Action is not null)
            {
                flyoutItem.Command = new RelayCommand(menuitem.Action);
            }
            InsertItem((ushort)index, flyoutItem);
        }

        protected override void InsertSeparator(int index)
        {
            InsertItem((ushort)index, CreateSeparator());
        }

        protected override int MenuItemsCount()
        {
            return _items.Count - 1;
        }
    }
}
