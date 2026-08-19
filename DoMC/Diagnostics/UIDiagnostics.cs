using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows.Forms;
using DoMCModuleControl;
using DoMCModuleControl.Logging;
using System.Runtime.CompilerServices;

namespace DoMC.Diagnostics
{

    public static class UIDiagnostics
    {
        private static readonly HashSet<Form> _attachedForms =
            new(ReferenceEqualityComparer.Instance);

        private static readonly HashSet<Control> _attachedControls =
            new(ReferenceEqualityComparer.Instance);

        private static readonly object _lock = new();
        private static ILogger Logger;

        public static void Initialize(MainController controller)
        {
            Logger = controller.GetLogger("UIDiagnostics");
            Log("========== UI DIAGNOSTICS START ==========");

            // Будем периодически проверять Application.OpenForms.
            // Это позволяет автоматически находить формы,
            // которые были созданы уже после запуска диагностики.
            Application.Idle += Application_Idle;

            // Обработчик исключений UI-потока.
            Application.ThreadException += Application_ThreadException;

            // На случай необработанного исключения.
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

            ScanForms();
        }

        private static void Application_Idle(object? sender, EventArgs e)
        {
            ScanForms();
        }

        /*private static void ScanForms()
        {
            foreach (Form form in Application.OpenForms)
            {
                AttachForm(form);
            }
        }*/
        private static void ScanForms()
        {
            if (Application.MessageLoop == false)
                return;

            if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
                return;

            foreach (Form form in Application.OpenForms)
            {
                AttachForm(form);
            }
        }

        private static void AttachForm(Form form)
        {
            if (form.IsDisposed)
                return;

            //           lock (_lock)
            {
                if (!_attachedForms.Add(form))
                    return;
            }

            Log($"FORM ATTACH   {GetFormName(form)}");

            form.Shown += Form_Shown;
            form.Activated += Form_Activated;
            form.FormClosing += Form_FormClosing;
            form.FormClosed += Form_FormClosed;

            AttachControls(form);
        }

        private static void AttachControls(Control parent)
        {
            foreach (Control control in parent.Controls)
            {
                AttachControl(control);

                if (control.HasChildren)
                    AttachControls(control);
            }
        }

        private static void AttachControl(Control control)
        {
            if (control.IsDisposed)
                return;

            //            lock (_lock)
            {
                if (!_attachedControls.Add(control))
                    return;
            }

            switch (control)
            {
                case Button button:
                    button.Click += Button_Click;
                    break;

                case CheckBox checkBox:
                    checkBox.CheckedChanged += CheckBox_CheckedChanged;
                    break;

                case ComboBox comboBox:
                    comboBox.SelectedIndexChanged += ComboBox_SelectedIndexChanged;
                    break;

                case TabControl tabControl:
                    tabControl.SelectedIndexChanged += TabControl_SelectedIndexChanged;
                    break;

                case ToolStrip toolStrip:
                    AttachToolStrip(toolStrip);
                    break;
            }

            // Если внутри UserControl/Panel/etc. есть другие контролы
            if (control.HasChildren)
            {
                AttachControls(control);
            }
        }

        private static void AttachToolStrip(ToolStrip toolStrip)
        {
            foreach (ToolStripItem item in toolStrip.Items)
            {
                AttachToolStripItem(item);
            }
        }

        private static void AttachToolStripItem(ToolStripItem item)
        {
            if (item is ToolStripMenuItem menuItem)
            {
                menuItem.Click += ToolStripItem_Click;

                foreach (ToolStripItem child in menuItem.DropDownItems)
                {
                    AttachToolStripItem(child);
                }
            }
            else
            {
                item.Click += ToolStripItem_Click;
            }
        }

        private static void Form_Shown(object? sender, EventArgs e)
        {
            if (sender is Form form)
            {
                Log($"FORM SHOWN    {GetFormName(form)}");

                // На случай, если контролы были добавлены
                // динамически после создания формы.
                AttachControls(form);
            }
        }

        private static void Form_Activated(object? sender, EventArgs e)
        {
            if (sender is Form form)
                Log($"FORM ACTIVE   {GetFormName(form)}");
        }

        private static void Form_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (sender is Form form)
            {
                Log(
                    $"FORM CLOSING  {GetFormName(form)} " +
                    $"Reason={e.CloseReason}, Cancel={e.Cancel}");
            }
        }

        private static void Form_FormClosed(object? sender, FormClosedEventArgs e)
        {
            if (sender is Form form)
            {
                Log($"FORM CLOSED   {GetFormName(form)}");
            }
        }

        private static void Button_Click(object? sender, EventArgs e)
        {
            if (sender is Button button)
            {
                Log(
                    $"BUTTON CLICK  " +
                    $"{GetControlPath(button)} " +
                    $"Text=\"{button.Text}\" " +
                    $"Enabled={button.Enabled} " +
                    $"Visible={button.Visible}");
            }
        }

        private static void ToolStripItem_Click(object? sender, EventArgs e)
        {
            if (sender is ToolStripItem item)
            {
                Log(
                    $"MENU CLICK    " +
                    $"{GetToolStripPath(item)} " +
                    $"Text=\"{item.Text}\"");
            }
        }

        private static void CheckBox_CheckedChanged(object? sender, EventArgs e)
        {
            if (sender is CheckBox checkBox)
            {
                Log(
                    $"CHECKBOX      " +
                    $"{GetControlPath(checkBox)} " +
                    $"Checked={checkBox.Checked}");
            }
        }

        private static void ComboBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (sender is ComboBox comboBox)
            {
                Log(
                    $"COMBO CHANGE  " +
                    $"{GetControlPath(comboBox)} " +
                    $"Index={comboBox.SelectedIndex} " +
                    $"Text=\"{comboBox.Text}\"");
            }
        }

        private static void TabControl_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (sender is TabControl tabControl)
            {
                string selected = tabControl.SelectedTab?.Name
                                   ?? tabControl.SelectedTab?.Text
                                   ?? "<none>";

                Log(
                    $"TAB CHANGE    " +
                    $"{GetControlPath(tabControl)} " +
                    $"Selected=\"{selected}\"");
            }
        }

        private static void Application_ThreadException(
            object? sender,
            ThreadExceptionEventArgs e)
        {
            Log(
                "!!! UI THREAD EXCEPTION !!!\r\n" +
                e.Exception);
        }

        private static void CurrentDomain_UnhandledException(
            object? sender,
            UnhandledExceptionEventArgs e)
        {
            Log(
                "!!! UNHANDLED EXCEPTION !!!\r\n" +
                e.ExceptionObject);
        }

        private static string GetFormName(Form form)
        {
            return $"{form.GetType().Name}" +
                   (string.IsNullOrWhiteSpace(form.Name)
                       ? ""
                       : $" Name={form.Name}");
        }

        private static string GetControlPath(Control control)
        {
            var parts = new List<string>();

            Control? current = control;

            while (current != null)
            {
                string name = string.IsNullOrWhiteSpace(current.Name)
                    ? current.GetType().Name
                    : $"{current.GetType().Name}({current.Name})";

                parts.Add(name);
                current = current.Parent;
            }

            parts.Reverse();

            return string.Join(" -> ", parts);
        }

        private static string GetToolStripPath(ToolStripItem item)
        {
            var parts = new List<string>();

            ToolStripItem? current = item;

            while (current != null)
            {
                parts.Add(
                    string.IsNullOrWhiteSpace(current.Name)
                        ? current.GetType().Name
                        : $"{current.GetType().Name}({current.Name})");

                current = current.OwnerItem;
            }

            parts.Reverse();

            return string.Join(" -> ", parts);
        }

        private static void Log(string message)
        {
            if (Logger != null)
            {
                Logger.Add(LoggerLevel.FullDetailedInformation, message);
            }

            // Здесь лучше использовать твой существующий Logger.
            //
            // Например:
            //
            // Logger.Log(LoggerLevel.Debug, message);
            //
            // Я пока оставил Debug.WriteLine, чтобы класс
            // не зависел от твоей конкретной системы логирования.
        }
    }
}
