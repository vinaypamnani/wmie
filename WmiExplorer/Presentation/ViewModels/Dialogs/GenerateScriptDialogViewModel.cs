using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text;
using System.Windows;
using WmiExplorer.Common.Base;
using WmiExplorer.Common.Logging;
using WmiExplorer.Models;
using WmiExplorer.Presentation.ViewModels.Helpers;
using WmiExplorer.Presentation.Views.Dialogs;

namespace WmiExplorer.Presentation.ViewModels.Dialogs;

/// <summary>
/// ViewModel for the GenerateScriptDialog that generates PowerShell scripts for WMI operations.
/// </summary>
public partial class GenerateScriptDialogViewModel : DisposableObservableObject
{
    public enum WmiModule
    {
        LegacyModule,
        CimCmdlets
    }

    [ObservableProperty]
    private string _computerName = Environment.MachineName;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyOutputCommand), nameof(SaveOutputCommand))]
    private string _executionOutput = string.Empty;

    [ObservableProperty]
    private string _generatedScript = string.Empty;

    [ObservableProperty]
    private bool _includeComments = true;

    [ObservableProperty]
    private bool _includeErrorHandling = true;

    private readonly string? _instancePath;

    [ObservableProperty]
    private bool _isExecuting = false;

    [ObservableProperty]
    private bool _isScriptEditable = false;

    private readonly ManagementScope _managementScope;
    private readonly Dictionary<string, object>? _parameterValues;

    [ObservableProperty]
    private string _scriptTitle = "Generated PowerShell Script";

    private readonly object _selectedItem;

    [ObservableProperty]
    private WmiModule _selectedModule = WmiModule.CimCmdlets;

    [ObservableProperty]
    private bool _useComputerName = false;

    [ObservableProperty]
    private bool _useCredentials = false;

    [ObservableProperty]
    private bool _useFullNamespace = false;

    [ObservableProperty]
    private bool _usePS7 = true;

    private readonly Window _window;

    /// <summary>
    /// Initializes a new instance of the GenerateScriptDialogViewModel.
    /// </summary>
    /// <param name="window">The dialog window instance</param>
    /// <param name="selectedItem">The WMI item to generate script for (WmiClass, WmiInstance, or WmiMethod)</param>
    /// <param name="managementScope">The WMI management scope</param>
    public GenerateScriptDialogViewModel(Window window, object selectedItem, ManagementScope managementScope)
        : this(window, selectedItem, managementScope, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the GenerateScriptDialogViewModel with parameter values.
    /// </summary>
    /// <param name="window">The dialog window instance</param>
    /// <param name="selectedItem">The WMI item to generate script for (WmiClass, WmiInstance, or WmiMethod)</param>
    /// <param name="managementScope">The WMI management scope</param>
    /// <param name="parameterValues">Dictionary of parameter names and their values (for methods)</param>
    /// <param name="instancePath">Relative path of the instance to run the method on (for instance methods)</param>
    public GenerateScriptDialogViewModel(Window window, object selectedItem, ManagementScope managementScope, Dictionary<string, object>? parameterValues, string? instancePath = null)
    {
        _instancePath = instancePath;
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _selectedItem = selectedItem ?? throw new ArgumentNullException(nameof(selectedItem));
        _managementScope = managementScope ?? throw new ArgumentNullException(nameof(managementScope));
        _parameterValues = parameterValues;

        // Set computer name from scope if available
        if (!string.IsNullOrWhiteSpace(_managementScope.Path?.Server))
        {
            ComputerName = _managementScope.Path.Server;
        }

        // Generate initial script
        GenerateScript();
    }

    /// <summary>
    /// Gets whether this is a method item (affects which script type options are shown).
    /// </summary>
    public bool IsMethodItem => _selectedItem is WmiMethod;

    /// <summary>
    /// Gets whether this is a queryable item (class or instance).
    /// </summary>
    public bool IsQueryableItem => _selectedItem is WmiClass or WmiInstance;

    /// <summary>
    /// Gets the item type description.
    /// </summary>
    public string ItemTypeDescription
    {
        get
        {
            return _selectedItem switch
            {
                WmiClass => "WMI Class",
                WmiInstance => "WMI Instance",
                WmiMethod => "WMI Method",
                _ => "Unknown"
            };
        }
    }

    /// <summary>
    /// Gets the namespace path from the management scope.
    /// </summary>
    public string NamespacePath => _managementScope.Path?.Path ?? "ROOT\\CIMV2";

    /// <summary>
    /// Gets the script type description for the current item.
    /// </summary>
    public string ScriptTypeDescription
    {
        get
        {
            return _selectedItem switch
            {
                WmiClass => "Query all instances of the class",
                WmiInstance => "Retrieve the specific instance",
                WmiMethod => "Execute the method",
                _ => "Unknown operation"
            };
        }
    }

    /// <summary>
    /// Gets the display name of the selected item.
    /// </summary>
    public string SelectedItemName
    {
        get
        {
            return _selectedItem switch
            {
                WmiClass wmiClass => wmiClass.ClassName ?? "Unknown Class",
                WmiInstance wmiInstance => $"{wmiInstance.ClassPath?.ClassName ?? "Unknown"} Instance",
                WmiMethod wmiMethod => $"{wmiMethod.Name ?? "Unknown"} Method",
                _ => "Unknown Item"
            };
        }
    }

    /// <summary>
    /// Command to cancel the dialog.
    /// </summary>
    [RelayCommand]
    private void Cancel()
    {
        _window.DialogResult = false;
        _window.Close();
    }

    /// <summary>
    /// Command to copy the execution output to clipboard.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasOutput))]
    private void CopyOutput()
    {
        try
        {
            Clipboard.SetText(ExecutionOutput);
            Log.Information("Execution output copied to clipboard");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to copy execution output to clipboard");
            MessageBoxDialog.Show($"Failed to copy execution output to clipboard: {ex.Message}", "Copy Error", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Error, _window);
        }
    }

    /// <summary>
    /// Command to copy the generated script to clipboard.
    /// </summary>
    [RelayCommand]
    private void CopyToClipboard()
    {
        try
        {
            Clipboard.SetText(GeneratedScript);
            Log.Information("Script copied to clipboard for {ItemType}: {ItemName}", ItemTypeDescription, SelectedItemName);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to copy script to clipboard");
            MessageBoxDialog.Show($"Failed to copy script to clipboard: {ex.Message}", "Copy Error", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Error, _window);
        }
    }

    /// <summary>
    /// Command to execute the generated script using PowerShell.
    /// </summary>
    [RelayCommand]
    private async Task ExecuteScriptAsync()
    {
        if (string.IsNullOrWhiteSpace(GeneratedScript))
        {
            MessageBoxDialog.Show("No script to execute.", "Execution Error", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Warning, _window);
            return;
        }

        try
        {
            IsExecuting = true;
            ExecutionOutput = "Executing script...\r\n";

            var tempScriptPath = Path.GetTempFileName() + ".ps1";

            // Create a wrapper script that disables formatting
            var wrapperScript = $@"
# Disable formatting and colors
if ($PSStyle) {{ $PSStyle.OutputRendering = 'PlainText' }}
$Host.UI.RawUI.ForegroundColor = 'White'
$Host.UI.RawUI.BackgroundColor = 'Black'

# Execute the actual script
{GeneratedScript}
";

            File.WriteAllText(tempScriptPath, wrapperScript, Encoding.UTF8);

            var processStartInfo = new ProcessStartInfo
            {
                FileName = UsePS7 ? "pwsh.exe" : "powershell.exe",
                Arguments = $"-ExecutionPolicy Bypass -NoProfile -NonInteractive -File \"{tempScriptPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Set environment variables to disable colors
            processStartInfo.EnvironmentVariables["NO_COLOR"] = "1";
            processStartInfo.EnvironmentVariables["TERM"] = "dumb";
            processStartInfo.EnvironmentVariables["FORCE_COLOR"] = "0";

            using var process = new Process { StartInfo = processStartInfo };
            process.Start();

            // Read both streams at once: the script blocks if either pipe fills up unread
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var output = await outputTask;
            var error = await errorTask;
            await process.WaitForExitAsync();

            var result = new StringBuilder();
            result.AppendLine($"Exit Code: {process.ExitCode}");
            result.AppendLine();

            if (!string.IsNullOrEmpty(output))
            {
                result.AppendLine("Output:");
                result.AppendLine(output);
            }

            if (!string.IsNullOrEmpty(error))
            {
                result.AppendLine("Errors:");
                result.AppendLine(error);
            }

            ExecutionOutput = result.ToString();

            // Clean up temp file
            try
            {
                File.Delete(tempScriptPath);
            }
            catch
            {
                // Ignore cleanup errors
            }

            Log.Information("Script executed successfully with exit code: {ExitCode}", process.ExitCode);
        }
        catch (Exception ex)
        {
            ExecutionOutput = $"Execution failed: {ex.Message}";
            Log.Error(ex, "Failed to execute script");
            MessageBoxDialog.Show($"Failed to execute script: {ex.Message}", "Execution Error", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Error, _window);
        }
        finally
        {
            IsExecuting = false;
        }
    }

    /// <summary>
    /// Generates the PowerShell script based on the selected item and options.
    /// </summary>
    private void GenerateScript()
    {
        try
        {
            var scriptBuilder = new StringBuilder();

            // Add header comments
            if (IncludeComments)
            {
                scriptBuilder.AppendLine("# PowerShell Script Generated by WMI Explorer");
                scriptBuilder.AppendLine($"# Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                scriptBuilder.AppendLine($"# Item Type: {ItemTypeDescription}");
                scriptBuilder.AppendLine($"# Item Name: {SelectedItemName}");

                // Show the actual namespace that will be used in the script
                var actualNamespace = UseFullNamespace ? NamespacePath : GetRelativeNamespacePath();
                scriptBuilder.AppendLine($"# Namespace: {actualNamespace}");
                scriptBuilder.AppendLine();
            }

            var generator = new PowerShellScriptGenerator
            {
                // Credentials only work when connecting to a computer by name
                ComputerName = UseComputerName || UseCredentials ? ComputerName : null,
                IncludeComments = IncludeComments,
                IncludeErrorHandling = IncludeErrorHandling,
                Namespace = UseFullNamespace ? NamespacePath : GetRelativeNamespacePath(),
                UseCredentials = UseCredentials,
                UseLegacyModule = SelectedModule == WmiModule.LegacyModule
            };

            scriptBuilder.Append(_selectedItem switch
            {
                WmiClass wmiClass => generator.ForClass(wmiClass.ClassName),
                WmiInstance wmiInstance => generator.ForInstance(wmiInstance.ClassPath.ClassName, wmiInstance.Path.RelativePath),
                WmiMethod wmiMethod => generator.ForMethod(wmiMethod, _parameterValues, _instancePath),
                _ => string.Empty
            });

            GeneratedScript = scriptBuilder.ToString();
            Log.Debug("Generated PowerShell script for {ItemType}: {ItemName}", ItemTypeDescription, SelectedItemName);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error generating PowerShell script");
            GeneratedScript = $"# Error generating script: {ex.Message}";
        }
    }

    /// <summary>
    /// Gets the relative namespace path from the selected WMI object.
    /// </summary>
    /// <returns>The relative namespace path</returns>
    private string GetRelativeNamespacePath()
    {
        return _selectedItem switch
        {
            WmiClass wmiClass => wmiClass.Path?.NamespacePath ?? "ROOT\\CIMV2",
            WmiInstance wmiInstance => wmiInstance.Path?.NamespacePath ?? "ROOT\\CIMV2",
            WmiMethod wmiMethod => _managementScope.Path?.NamespacePath ?? "ROOT\\CIMV2",
            _ => "ROOT\\CIMV2"
        };
    }

    /// <summary>
    /// Determines if the copy output command can be executed.
    /// </summary>
    private bool HasOutput() => !string.IsNullOrWhiteSpace(ExecutionOutput);

    partial void OnComputerNameChanged(string value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnIncludeCommentsChanged(bool value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnIncludeErrorHandlingChanged(bool value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnIsScriptEditableChanged(bool value)
    {
        // When user disables script editing, regenerate the script with current options
        if (!value)
        {
            GenerateScript();
        }
    }

    /// <summary>
    /// Called when script generation options change.
    /// </summary>
    partial void OnSelectedModuleChanged(WmiModule value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnUseComputerNameChanged(bool value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnUseCredentialsChanged(bool value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnUseFullNamespaceChanged(bool value)
    {
        if (!IsScriptEditable)
        {
            GenerateScript();
        }
    }

    partial void OnUsePS7Changed(bool value)
    {
        // No need to regenerate script for this change
    }

    /// <summary>
    /// Command to save the execution output to a file.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasOutput))]
    private void SaveOutput()
    {
        try
        {
            var saveFileDialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "Text Files (*.txt)|*.txt|Log Files (*.log)|*.log|All Files (*.*)|*.*",
                DefaultExt = "txt",
                FileName = $"WMI_Output_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
            };

            if (saveFileDialog.ShowDialog() == true)
            {
                File.WriteAllText(saveFileDialog.FileName, ExecutionOutput, Encoding.UTF8);
                Log.Information("Execution output saved to file: {FileName}", saveFileDialog.FileName);
                MessageBoxDialog.Show($"Execution output saved successfully to:\n{saveFileDialog.FileName}", "Save Successful", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Information, _window);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save execution output to file");
            MessageBoxDialog.Show($"Failed to save execution output to file: {ex.Message}", "Save Error", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Error, _window);
        }
    }

    /// <summary>
    /// Command to save the script to a file.
    /// </summary>
    [RelayCommand]
    private void SaveToFile()
    {
        try
        {
            var saveFileDialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "PowerShell Scripts (*.ps1)|*.ps1|All Files (*.*)|*.*",
                DefaultExt = "ps1",
                FileName = $"WMI_Script_{DateTime.Now:yyyyMMdd_HHmmss}.ps1"
            };

            if (saveFileDialog.ShowDialog() == true)
            {
                File.WriteAllText(saveFileDialog.FileName, GeneratedScript, Encoding.UTF8);
                Log.Information("Script saved to file: {FileName}", saveFileDialog.FileName);
                MessageBoxDialog.Show($"Script saved successfully to:\n{saveFileDialog.FileName}", "Save Successful", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Information, _window);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save script to file");
            MessageBoxDialog.Show($"Failed to save script to file: {ex.Message}", "Save Error", MessageBoxDialogButton.OK, MessageBoxDialogIcon.Error, _window);
        }
    }
}