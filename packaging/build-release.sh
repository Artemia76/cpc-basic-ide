#!/usr/bin/env bash
# Prépare la version Linux à publier : dossier autonome + archive .tar.gz + somme de contrôle (D283).
# Même contenu que build-release.cmd (Windows). Usage : packaging/build-release.sh
# Le script se place lui-même à la racine du dépôt ; seuls les fichiers du paquet Linux sont remplacés dans release/.
set -euo pipefail
trap 'echo; echo "ERREUR : la préparation a échoué. Copiez les messages ci-dessus." >&2' ERR
cd "$(dirname "${BASH_SOURCE[0]}")/.."

# Le numéro de version n'est écrit qu'à un endroit : Directory.Build.props
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
if [[ ! $VERSION =~ ^[0-9]+(\.[0-9]+)+[0-9A-Za-z.-]*$ ]]; then
    echo "ERREUR : numéro de version introuvable dans Directory.Build.props." >&2
    exit 1
fi
NAME=CpcBasic-$VERSION-linux-x64
OUT=release/$NAME

echo "=== Nettoyage ==="
rm -rf "$OUT" "$OUT.tar.gz" "$OUT.tar.gz.sha256"
mkdir -p "$OUT/examples"

echo "=== Publication de l'éditeur (peut prendre une minute) ==="
dotnet publish src/CpcIde -c Release -r linux-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "$OUT"

echo "=== Ajout des fichiers d'accompagnement ==="
# Programmes, données de LOAD (D208) et images compactées d'UNPACK (D269) ; majuscules ou non
find examples -maxdepth 1 -type f \( -iname '*.bas' -o -iname '*.bin' -o -iname '*.cmp' \) -exec cp -t "$OUT/examples" {} +
cp docs/COMPATIBILITE-LOCOMOTIVE.md "$OUT/COMPATIBILITE.md"
cp docs/RUNTIME-EXCEPTION.md "$OUT/EXCEPTION-LIAISON.md"
cp packaging/LISEZMOI.txt packaging/LISEZMOI-LINUX.txt packaging/cpc-basic-ide.svg packaging/installer.sh LICENSE "$OUT/"
chmod 755 "$OUT/CpcIde" "$OUT/installer.sh"

echo "=== Liste des fichiers (pour installer.sh, D284) ==="
(cd "$OUT" && find . -type f ! -name fichiers.sha256 -printf '%P\0' | sort -z | xargs -0 sha256sum > fichiers.sha256)

echo "=== Création de l'archive .tar.gz ==="
# tar garde le droit d'exécution de CpcIde, qu'un .zip peut perdre
tar -C release --sort=name --owner=0 --group=0 --numeric-owner -czf "$OUT.tar.gz" "$NAME"

echo "=== Somme de contrôle SHA256 (à copier dans la description de la version) ==="
(cd release && sha256sum "$NAME.tar.gz" | tee "$NAME.tar.gz.sha256")

echo
echo "Terminé : $OUT.tar.gz"
