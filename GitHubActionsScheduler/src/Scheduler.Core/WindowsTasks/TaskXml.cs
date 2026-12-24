using System.Xml;
using System.Xml.Linq;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.WindowsTasks;

internal static class TaskXml
{
    private const string Source = "GitHubActionsScheduler.Dispatcher.v1";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    internal static string Build(WindowsTaskDefinition task, string sid, DateTimeOffset now)
    {
        var start = now.UtcDateTime.AddMinutes(1);
        var trigger = new XElement(Ns + "TimeTrigger",
            new XElement(Ns + "Repetition", new XElement(Ns + "Interval", XmlConvert.ToString(task.Interval))),
            new XElement(Ns + "StartBoundary", start.ToString("yyyy-MM-ddTHH:mm:00Z", System.Globalization.CultureInfo.InvariantCulture)));

        return new XElement(Ns + "Task", new XAttribute("version", "1.2"),
            new XElement(Ns + "RegistrationInfo", new XElement(Ns + "Source", Source)),
            new XElement(Ns + "Triggers", trigger),
            new XElement(Ns + "Principals",
                new XElement(Ns + "Principal", new XAttribute("id", "User"),
                    new XElement(Ns + "UserId", sid),
                    new XElement(Ns + "LogonType", "InteractiveToken"),
                    new XElement(Ns + "RunLevel", "LeastPrivilege"))),
            new XElement(Ns + "Settings",
                new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(Ns + "DisallowStartIfOnBatteries", false),
                new XElement(Ns + "StopIfGoingOnBatteries", false),
                new XElement(Ns + "StartWhenAvailable", true)),
            new XElement(Ns + "Actions", new XAttribute("Context", "User"),
                new XElement(Ns + "Exec",
                    new XElement(Ns + "Command", task.ExecutablePath),
                    new XElement(Ns + "WorkingDirectory", task.WorkingDirectory))))
            .ToString(SaveOptions.DisableFormatting);
    }

    // Windows が補う既定値や開始日時は比較から除き、所有者と起動条件を照合する。
    internal static string? RegisteredUser(string xml, WindowsTaskDefinition task)
    {
        var root = XElement.Parse(xml);
        XElement? Only(string container, string element)
        {
            var children = root.Element(Ns + container)?.Elements().ToArray();
            return children is [var child] && child.Name == Ns + element ? child : null;
        }

        var action = Only("Actions", "Exec");
        var principal = Only("Principals", "Principal");
        var trigger = Only("Triggers", "TimeTrigger");
        var settings = root.Element(Ns + "Settings");
        var repetition = trigger?.Element(Ns + "Repetition");
        var user = principal?.Element(Ns + "UserId")?.Value;
        var matches = root.Name == Ns + "Task" && root.Element(Ns + "RegistrationInfo")?.Element(Ns + "Source")?.Value == Source
            && principal?.Element(Ns + "LogonType")?.Value == "InteractiveToken"
            && principal.Element(Ns + "RunLevel")?.Value is (null or "LeastPrivilege")
            && action?.Element(Ns + "Command")?.Value == task.ExecutablePath
            && action.Element(Ns + "WorkingDirectory")?.Value == task.WorkingDirectory
            && string.IsNullOrEmpty(action.Element(Ns + "Arguments")?.Value)
            && settings?.Element(Ns + "MultipleInstancesPolicy")?.Value == "IgnoreNew"
            && settings.Element(Ns + "StartWhenAvailable")?.Value == "true"
            && repetition?.Element(Ns + "Interval")?.Value == "PT1M"
            && repetition.Element(Ns + "Duration") is null
            && trigger!.Element(Ns + "StartBoundary") is not null
            && trigger.Element(Ns + "EndBoundary") is null
            && trigger.Element(Ns + "Enabled")?.Value is null or "true";
        return matches ? user : null;
    }
}
