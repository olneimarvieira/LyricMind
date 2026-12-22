using System.Security.Cryptography;
using System.Text;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Alignment;

/// <summary>
/// Regras puras e determinísticas de assinatura estrutural de música e cálculo de peso
/// de transições aprendidas (com decaimento temporal e teto estrito de segurança).
/// </summary>
public static class SongTransitionWeights
{
    /// <summary>Teto absoluto do bônus aprendido no score — a voz real sempre vence o histórico.</summary>
    public const double MaxLearnedBonus = 0.06;

    /// <summary>Meia-vida de 45 dias: se a igreja mudar o arranjo, o histórico antigo perde força naturalmente.</summary>
    public const double HalfLifeDays = 45.0;

    /// <summary>
    /// Calcula uma assinatura estrutural estável da música (título + quantidade + textos normalizados dos slides).
    /// Qualquer inserção, remoção ou reordenação de slides no Holyrics gera outra assinatura, invalidando
    /// automaticamente pesos antigos para nunca saltar para um índice deslocado.
    /// </summary>
    public static string ComputeSongSignature(Song song)
    {
        ArgumentNullException.ThrowIfNull(song);

        StringBuilder sb = new();
        sb.Append(TextNormalizer.Normalize(song.Title));
        sb.Append('|');
        sb.Append(song.Items.Count);
        foreach (Slide slide in song.Items)
        {
            sb.Append('\u001F');
            sb.Append(slide.Index);
            sb.Append(':');
            sb.Append(TextNormalizer.Normalize(slide.Text));
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..24];
    }

    /// <summary>
    /// Converte observações de uma transição `(from -> to)` em um bônus de score em `[0.0, MaxLearnedBonus]`,
    /// aplicando peso maior para confirmações manuais (1.6x), penalidade forte para correções negativas (2.2x)
    /// e decaimento exponencial por recência (meia-vida de 45 dias).
    /// </summary>
    public static double ComputeDecayedBonus(
        double autoHits,
        double manualHits,
        double penalties,
        DateTimeOffset lastSeenUtc,
        DateTimeOffset nowUtc)
    {
        double ageDays = Math.Max(0.0, (nowUtc - lastSeenUtc).TotalDays);
        double decay = Math.Pow(0.5, ageDays / HalfLifeDays);

        double netEvidence = ((autoHits * 1.0) + (manualHits * 1.6) - (penalties * 2.2)) * decay;
        if (netEvidence <= 0.25)
        {
            return 0.0;
        }

        // Curva suave saturada (1 - e^(-x/3)) limitada rigidamente a MaxLearnedBonus (+0.06)
        double scaled = MaxLearnedBonus * (1.0 - Math.Exp(-netEvidence / 3.0));
        return Math.Round(Math.Clamp(scaled, 0.0, MaxLearnedBonus), 4);
    }
}
