// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

namespace CpcBasic.Core;

/// <summary>
/// Cherche des fichiers sans regarder les majuscules, sur tous les systèmes : sous Linux, « *.bas » ne trouve pas
/// JEU.BAS par défaut, alors que Windows le trouve (D281).
/// </summary>
public static class FileSearch
{
    // Les autres réglages sont ceux de Directory.GetFiles(dossier, modèle)
    static readonly EnumerationOptions AnyCase = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Win32,
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };

    /// <summary>Les fichiers du dossier (sans ses sous-dossiers) dont le nom suit le modèle, par exemple « *.bas ».</summary>
    public static IEnumerable<string> Files(string folder, string pattern) => Directory.EnumerateFiles(folder, pattern, AnyCase);
}
