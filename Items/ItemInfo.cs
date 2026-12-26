using System;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Models.Potions;

namespace TrainingGround;

internal static class ItemInfo
{
    internal static bool Selectable(AbstractModel model) => !model.IsMock &&
        model is not (DeprecatedCard or DeprecatedRelic or DeprecatedPotion);

    internal static string TitleOf(AbstractModel item)
    {
        try
        {
            var text = item switch
            {
                CardModel c => c.Title,
                EnchantmentModel e => e.Title.GetFormattedText(),
                RelicModel r => r.Title.GetFormattedText(),
                PotionModel p => p.Title.GetFormattedText(),
                _ => item.Id.Entry
            };
            return Plain(text);
        }
        catch (Exception) { return item.Id.Entry; }
    }

    internal static string Plain(string text)
    {
        text = Regex.Replace(text, @"\[img[^\]]*\](.*?)\[/img\]", m =>
        {
            string image = m.Groups[1].Value;
            if (image.Contains("star")) return Lang.Text("星");
            if (image.Contains("energy")) return Lang.Text("能量");
            return "";
        });
        return Regex.Replace(text, @"\[/?[a-zA-Z][^\]]*\]", "").Trim();
    }
}
