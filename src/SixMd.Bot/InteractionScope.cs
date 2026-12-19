using Discord;
namespace SixMd.Bot;

// A preview gets a separate custom-ID namespace. Normal handlers never consume it.
public sealed class InteractionScope(string prefix)
{
    public string Encode(string id) => id.StartsWith(prefix, StringComparison.Ordinal) ? id : prefix + id;
    public string? Decode(string id) => id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : null;
    public MessageComponent Encode(MessageComponent controls) => Encode(controls.Components);
    public MessageComponent Encode(IEnumerable<IMessageComponent> controls)
    {
        var builder = new ComponentBuilder(); var rowIndex = 0;
        foreach (var row in controls.OfType<ActionRowComponent>()) {
            foreach (var component in row.Components) {
                if (component is ButtonComponent button) {
                    var copy = new ButtonBuilder(button);
                    if (button.CustomId != null) copy.WithCustomId(Encode(button.CustomId));
                    builder.WithButton(copy, rowIndex);
                } else if (component is SelectMenuComponent menu) builder.WithSelectMenu(new SelectMenuBuilder(menu).WithCustomId(Encode(menu.CustomId)), rowIndex);
                else throw new InvalidOperationException("Unsupported scoped interaction component.");
            }
            rowIndex++;
        }
        return builder.Build();
    }
}
