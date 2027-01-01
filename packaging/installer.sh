#!/usr/bin/env bash
# Installe CPC BASIC IDE pour l'utilisateur courant, avec son icône dans le menu des applications (D284).
#   ./installer.sh                 installe, ou met à jour
#   ./installer.sh --desinstaller  enlève le programme ; garde vos fichiers et vos réglages
# Tout va dans le dossier personnel : pas besoin de sudo.
set -euo pipefail

erreur() { echo "ERREUR : $*" >&2; exit 1; }

[[ $EUID -ne 0 ]] || erreur "lancez ce script sans sudo : il installe dans votre dossier personnel."

ICI=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
DONNEES=${XDG_DATA_HOME:-${HOME:?}/.local/share}
[[ $DONNEES == /* ]] || erreur "XDG_DATA_HOME doit être un chemin complet."
DEST=$DONNEES/cpc-basic-ide
MENU=$DONNEES/applications/cpc-basic-ide.desktop
ICONE=$DONNEES/icons/hicolor/scalable/apps/cpc-basic-ide.svg
LISTE=fichiers.sha256                      # les fichiers du paquet et leurs sommes, écrits par build-release.sh
MARQUE=.installe-par-cpc-basic-ide         # dit que le dossier est à nous, même s'il n'y reste que des fichiers gardés

# Le bureau relit ses menus et ses icônes ; sans ces outils, il le fait à la prochaine session
rafraichir() {
    touch "$DONNEES/icons/hicolor" 2>/dev/null || true
    update-desktop-database "$DONNEES/applications" >/dev/null 2>&1 || true
    gtk-update-icon-cache -q -t -f "$DONNEES/icons/hicolor" >/dev/null 2>&1 || true
    { kbuildsycoca6 || kbuildsycoca5; } >/dev/null 2>&1 || true
}

# Enlève les fichiers de la version installée, seulement ceux du paquet.
# Un fichier modifié depuis (un exemple, par exemple) est gardé, sous le nom FICHIER.modifie
enlever_ancien() {
    local ligne fichier change
    declare -A modifies=()
    while IFS= read -r change; do
        modifies["${change%: *}"]=1
    done < <(cd "$DEST" && LC_ALL=C sha256sum -c --quiet "$LISTE" 2>/dev/null || true)
    while IFS= read -r ligne; do
        fichier=${ligne:66}
        [[ -n $fichier && $fichier != /* && $fichier != *..* ]] || continue
        [[ -f $DEST/$fichier ]] || continue
        if [[ -n ${modifies[$fichier]:-} ]]; then
            mv --backup=numbered -- "$DEST/$fichier" "$DEST/$fichier.modifie"
            echo "Gardé, car vous l'avez modifié : $DEST/$fichier.modifie"
        else
            rm -- "${DEST:?}/${fichier:?}"
        fi
    done < "$DEST/$LISTE"
    rm -- "${DEST:?}/${LISTE:?}"
    find "${DEST:?}" -mindepth 1 -depth -type d -empty -delete
}

installer() {
    local ligne fichier
    [[ -f $ICI/$LISTE && -f $ICI/CpcIde ]] || erreur "lancez ce script depuis le dossier du paquet extrait."
    [[ $ICI != "$(realpath -m "$DEST")" ]] || erreur "CPC BASIC IDE est déjà installé ici. Pour mettre à jour, lancez le script du nouveau paquet."
    [[ $DEST != *[\"\`\$\\%]* ]] || erreur "le chemin $DEST contient un caractère que le menu des applications n'accepte pas."
    while IFS= read -r ligne; do
        [[ -f $ICI/${ligne:66} ]] || erreur "paquet incomplet, il manque ${ligne:66}. Extrayez de nouveau l'archive."
    done < "$ICI/$LISTE"

    if [[ -f $DEST/$LISTE ]]; then
        echo "Mise à jour de la version installée..."
        enlever_ancien
    elif [[ -d $DEST && -n $(ls -A "$DEST") && ! -f $DEST/$MARQUE ]]; then
        erreur "$DEST existe déjà et n'a pas été créé par ce script. Renommez-le, puis recommencez."
    fi

    mkdir -p "$DEST" "$(dirname "$MENU")" "$(dirname "$ICONE")"
    : > "$DEST/$MARQUE"
    while IFS= read -r ligne; do
        fichier=${ligne:66}
        mkdir -p "$DEST/$(dirname "$fichier")"
        # Un de vos fichiers porte ce nom, ajouté au paquet depuis : il est gardé
        [[ ! -e $DEST/$fichier ]] || mv --backup=numbered -- "$DEST/$fichier" "$DEST/$fichier.modifie"
        cp -p -- "$ICI/$fichier" "$DEST/$fichier"
    done < "$ICI/$LISTE"
    cp -- "$ICI/$LISTE" "$DEST/$LISTE"

    cp -- "$ICI/cpc-basic-ide.svg" "$ICONE"
    cat > "$MENU" <<FIN
[Desktop Entry]
Type=Application
Name=CPC BASIC IDE
GenericName=BASIC editor and compiler for Amstrad CPC
GenericName[fr]=Éditeur et compilateur BASIC pour Amstrad CPC
Comment=Create games for the Amstrad CPC in BASIC
Comment[fr]=Créer des jeux pour Amstrad CPC en BASIC
Exec="$DEST/CpcIde"
Icon=cpc-basic-ide
Terminal=false
Categories=Development;IDE;
Keywords=amstrad;cpc;basic;z80;gx4000;
StartupWMClass=CpcIde
FIN
    rafraichir
    echo "CPC BASIC IDE est installé : cherchez « CPC BASIC IDE » dans le menu des applications."
    echo "Dossier : $DEST"
    echo "Pour l'enlever : \"$DEST/installer.sh\" --desinstaller"
}

desinstaller() {
    [[ -f $DEST/$LISTE ]] || erreur "CPC BASIC IDE n'est pas installé dans $DEST."
    cd /
    enlever_ancien
    rm -f -- "${MENU:?}" "${ICONE:?}"
    if [[ $(ls -A "$DEST") == "$MARQUE" ]]; then
        rm -- "${DEST:?}/${MARQUE:?}"
        rmdir -- "${DEST:?}"
    fi
    rafraichir
    echo "CPC BASIC IDE est enlevé. Vos réglages sont gardés (${XDG_CONFIG_HOME:-$HOME/.config}/CpcBasicIde)."
    [[ ! -d $DEST ]] || echo "Vos fichiers sont gardés dans $DEST"
}

case ${1:-} in
    "") installer ;;
    --desinstaller) desinstaller ;;
    -h|--help|--aide) sed -n '2,5s/^# \{0,1\}//p' "${BASH_SOURCE[0]}" ;;
    *) erreur "option inconnue : $1. Essayez --aide." ;;
esac
exit
