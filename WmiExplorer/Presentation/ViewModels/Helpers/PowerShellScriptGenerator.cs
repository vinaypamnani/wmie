using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WmiExplorer.Models;

namespace WmiExplorer.Presentation.ViewModels.Helpers;

/// <summary>
/// Generates PowerShell scripts that query WMI classes and instances or execute WMI methods.
/// </summary>
internal sealed partial class PowerShellScriptGenerator
{
    // Deliberately invalid WQL, so an unedited script fails instead of matching every instance.
    private const string FilterPlaceholder = "<KeyProperty = \"value\">";

    /// <summary>The target computer, or null to leave it out of the script.</summary>
    public string? ComputerName { get; init; }

    public bool IncludeComments { get; init; }
    public bool IncludeErrorHandling { get; init; }
    public required string Namespace { get; init; }
    public bool UseCredentials { get; init; }

    /// <summary>Use the legacy WMI cmdlets (Windows PowerShell only) instead of the CIM cmdlets.</summary>
    public bool UseLegacyModule { get; init; }

    // CIM query cmdlets have no -Credential parameter; credentials need a CimSession.
    private string ConnectionArguments
    {
        get
        {
            if (UseCredentials && !UseLegacyModule)
                return " -CimSession $Session";

            return (HasComputerName ? " -ComputerName $ComputerName" : "") + (UseCredentials ? " -Credential $Credential" : "");
        }
    }

    private bool HasComputerName => !string.IsNullOrWhiteSpace(ComputerName);

    public string ForClass(string className)
    {
        var script = new StringBuilder();
        AppendConnectionParameters(script);
        AppendComment(script, "Query all instances of the WMI class");
        script.AppendLine($"$ClassName = {Quote(className)}");
        AppendBody(script, "Failed to query WMI class",
        [
            $"$Instances = {GetInstancesCommand(withFilter: false)}",
            "$Instances | Format-Table -AutoSize",
        ]);
        return script.ToString();
    }

    /// <param name="className">The class name of the instance</param>
    /// <param name="relativePath">The relative path of the instance, e.g. Win32_Process.Handle="4"</param>
    public string ForInstance(string className, string relativePath)
    {
        var filter = FilterFromPath(relativePath);

        var script = new StringBuilder();
        AppendConnectionParameters(script);
        AppendComment(script, "Query specific WMI instance");
        script.AppendLine($"$ClassName = {Quote(className)}");
        AppendFilter(script, filter);
        AppendBody(script, "Failed to get WMI instance",
        [
            $"$Instance = {GetInstancesCommand(withFilter: filter != "")}",
            "$Instance | Format-List",
        ]);
        return script.ToString();
    }

    /// <param name="method">The method to execute</param>
    /// <param name="parameterValues">The chosen parameter values, or null to list every parameter for the user to fill in</param>
    /// <param name="instancePath">The relative path of the target instance. Ignored for static methods.</param>
    public string ForMethod(WmiMethod method, IReadOnlyDictionary<string, object>? parameterValues, string? instancePath)
    {
        var script = new StringBuilder();
        AppendConnectionParameters(script);
        AppendComment(script, "Execute WMI method");
        script.AppendLine($"$ClassName = {Quote(method.ClassName)}");
        script.AppendLine($"$MethodName = {Quote(method.Name)}");

        string? filter = null;
        if (!method.IsStatic)
        {
            filter = FilterFromPath(instancePath);
            AppendFilter(script, filter);
        }

        bool hasParameters = AppendMethodParameters(script, method, parameterValues);

        var body = new List<string>();
        if (!method.IsStatic)
            body.Add($"$Target = {GetInstancesCommand(withFilter: filter != "")}");
        else if (UseLegacyModule)
            body.Add($"$Target = Get-WmiObject -List -Class $ClassName -Namespace $Namespace{ConnectionArguments} -ErrorAction Stop");
        else
            body.Add($"$Target = Get-CimClass -ClassName $ClassName -Namespace $Namespace{ConnectionArguments} -ErrorAction Stop");

        if (UseLegacyModule)
        {
            // Pass parameters by name: positional arguments break when optional parameters are left out
            body.Add("$InParams = $Target.GetMethodParameters($MethodName)");
            if (hasParameters)
                body.Add("foreach ($Name in $Params.Keys) { $InParams.psbase.Properties[$Name].Value = $Params[$Name] }");
            body.Add("$Result = $Target.InvokeMethod($MethodName, $InParams, $null)");
        }
        else
        {
            var target = method.IsStatic ? "-CimClass" : "-InputObject";
            var arguments = hasParameters ? " -Arguments $Params" : "";
            body.Add($"$Result = Invoke-CimMethod {target} $Target -MethodName $MethodName{arguments}{ConnectionArguments} -ErrorAction Stop");
        }

        body.Add("$Result");
        AppendBody(script, "Failed to execute WMI method", body);
        return script.ToString();
    }

    /// <summary>
    /// Converts a relative instance path to a WQL filter: Class.A="x",B=1 becomes A="x" AND B=1.
    /// Returns an empty string for singletons (no filter needed) and null if the path has no named keys.
    /// </summary>
    internal static string? FilterFromPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        if (relativePath.EndsWith("=@", StringComparison.Ordinal))
            return "";

        int dot = relativePath.IndexOf('.');
        if (dot < 0 || relativePath.IndexOf('=') < dot)
            return null;

        // Key values can contain commas, so only split on commas outside quotes
        var filter = new StringBuilder();
        bool inQuotes = false;
        for (int i = dot + 1; i < relativePath.Length; i++)
        {
            char c = relativePath[i];
            if (inQuotes && c == '\\' && i + 1 < relativePath.Length)
            {
                filter.Append(c).Append(relativePath[++i]);
                continue;
            }

            if (c == '"')
                inQuotes = !inQuotes;

            if (c == ',' && !inQuotes)
                filter.Append(" AND ");
            else
                filter.Append(c);
        }
        return filter.ToString();
    }

    /// <summary>
    /// Formats a value as a PowerShell literal.
    /// </summary>
    internal static string FormatValue(object? value) => value switch
    {
        null => "$null",
        string s => Quote(s),
        bool b => b ? "$true" : "$false",
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
            => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        DateTime dt => $"(Get-Date '{dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}')",
        IEnumerable items => $"@({string.Join(", ", items.Cast<object?>().Select(FormatValue))})",
        _ => Quote(value.ToString() ?? string.Empty)
    };

    /// <summary>
    /// Quotes a string as a PowerShell single-quoted literal. PowerShell also accepts
    /// typographic single quotes as delimiters, so those must be doubled too.
    /// </summary>
    internal static string Quote(string value) => $"'{SingleQuotes().Replace(value, "$0$0")}'";

    [GeneratedRegex("['\u2018\u2019\u201A\u201B]")]
    private static partial Regex SingleQuotes();

    private static string DefaultValue(WmiParameter parameter)
    {
        if (parameter.IsArray)
            return "@()";

        return TypeName(parameter).ToLowerInvariant() switch
        {
            "string" => "''",
            "uint32" or "int32" or "sint32" or "uint16" or "int16" or "sint16" or "uint8" or "int8" or "sint8" => "0",
            "uint64" or "int64" or "sint64" => "0",
            "real32" or "real64" => "0.0",
            "boolean" => "$false",
            "datetime" => "(Get-Date)",
            _ => "$null"
        };
    }

    private static bool IsObject(WmiParameter parameter) =>
        TypeName(parameter).StartsWith("object", StringComparison.OrdinalIgnoreCase);

    private static string TypeName(WmiParameter parameter) => parameter.CimType ?? parameter.Type ?? "Unknown";

    /// <summary>
    /// Appends the main commands, wrapped in error handling if enabled.
    /// </summary>
    private void AppendBody(StringBuilder script, string errorMessage, IEnumerable<string> commands)
    {
        var lines = commands.ToList();
        if (UseCredentials && !UseLegacyModule)
        {
            var computer = HasComputerName ? " -ComputerName $ComputerName" : "";
            lines.Insert(0, $"$Session = New-CimSession{computer} -Credential $Credential -ErrorAction Stop");
            lines.Add("Remove-CimSession -CimSession $Session");
        }

        script.AppendLine();
        if (!IncludeErrorHandling)
        {
            lines.ForEach(line => script.AppendLine(line));
            return;
        }

        script.AppendLine("try {");
        lines.ForEach(line => script.AppendLine($"    {line}"));
        script.AppendLine("}");
        script.AppendLine("catch {");
        script.AppendLine($"    Write-Error \"{errorMessage}: $($_.Exception.Message)\"");
        script.AppendLine("}");
    }

    private void AppendComment(StringBuilder script, string comment)
    {
        if (IncludeComments)
            script.AppendLine($"# {comment}");
    }

    private void AppendConnectionParameters(StringBuilder script)
    {
        AppendComment(script, "Connection Parameters");
        if (HasComputerName)
            script.AppendLine($"$ComputerName = {Quote(ComputerName!)}");

        script.AppendLine($"$Namespace = {Quote(Namespace)}");

        if (UseCredentials)
        {
            script.AppendLine("$Username = 'YOUR_USERNAME'  # Replace with actual username");
            script.AppendLine("$Password = ConvertTo-SecureString -String 'YOUR_PASSWORD' -AsPlainText -Force # Replace with actual password");
            script.AppendLine("$Credential = New-Object System.Management.Automation.PSCredential($Username, $Password)");
        }

        script.AppendLine();
    }

    private static void AppendFilter(StringBuilder script, string? filter)
    {
        if (filter == null)
            script.AppendLine($"$Filter = {Quote(FilterPlaceholder)}  # Replace with a filter that matches one instance");
        else if (filter != "")
            script.AppendLine($"$Filter = {Quote(filter)}");
    }

    /// <summary>
    /// Appends the $Params hashtable. Returns false if there are no parameters to pass.
    /// </summary>
    private static bool AppendMethodParameters(StringBuilder script, WmiMethod method, IReadOnlyDictionary<string, object>? values)
    {
        var lines = new List<string>();
        bool any = false;
        foreach (var parameter in method.InParameters)
        {
            if (string.IsNullOrEmpty(parameter.Name))
                continue;

            var optional = parameter.HasOptionalQualifier ? ", optional" : "";
            var description = $"{TypeName(parameter)}{(parameter.IsArray ? "[]" : "")}{optional}";
            if (IsObject(parameter))
            {
                lines.Add($"    # {parameter.Name}: {description} (object parameters are not supported)");
            }
            else if (values == null)
            {
                lines.Add($"    {parameter.Name} = {DefaultValue(parameter)}  # {description} (fill in value)");
                any = true;
            }
            else if (values.TryGetValue(parameter.Name, out var value))
            {
                lines.Add($"    {parameter.Name} = {FormatValue(value)}  # {description} (from dialog)");
                any = true;
            }
        }

        if (lines.Count > 0)
        {
            script.AppendLine();
            script.AppendLine("$Params = @{");
            lines.ForEach(line => script.AppendLine(line));
            script.AppendLine("}");
        }
        return any;
    }

    private string GetInstancesCommand(bool withFilter)
    {
        var command = UseLegacyModule ? "Get-WmiObject -Class" : "Get-CimInstance -ClassName";
        var filter = withFilter ? " -Filter $Filter" : "";
        return $"{command} $ClassName -Namespace $Namespace{filter}{ConnectionArguments} -ErrorAction Stop";
    }
}
