using System;
using System.Globalization;

namespace Instante.Core
{
    /// <summary>Idioma do programa: português quando o Windows está em português; inglês nos demais.</summary>
    internal static class L
    {
        // A variável serve para testes e capturas de tela; os processos filhos a herdam.
        public static readonly bool Portuguese =
            (Environment.GetEnvironmentVariable("HISTORICOPIA_LANG") ?? CultureInfo.CurrentUICulture.Name).StartsWith("pt", StringComparison.OrdinalIgnoreCase);

        /// <summary>Para nomes de meses e dias, que acompanham o idioma dos textos e não o formato regional.</summary>
        public static readonly CultureInfo Culture =
            CultureInfo.CurrentCulture.Name.StartsWith(Portuguese ? "pt" : "en", StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(Portuguese ? "pt-BR" : "en-US");

        public static string T(string portuguese, string english) => Portuguese ? portuguese : english;
    }
}