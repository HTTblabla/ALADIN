public class RibbonButtonInfo
{
    public string Group { get; }

    public string Name { get; }
    public string Text { get; }
    public string CommandClass { get; }
    public string ToolTip { get; }
    public string SmallIcon { get; }
    public string LargeIcon { get; }

    public RibbonButtonInfo(
        string group,
        string name,
        string text,
        string commandClass,
        string toolTip,
        string smallIcon,
        string largeIcon)
    {
        Group = group;

        Name = name;
        Text = text;
        CommandClass = commandClass;
        ToolTip = toolTip;
        SmallIcon = smallIcon;
        LargeIcon = largeIcon;
    }
}