@echo off
chcp 65001 >nul
cd /d "%~dp0"

REM Création du dossier "Encodes" s'il n'existe pas déjà
if not exist "Encodes" mkdir "Encodes"

REM Menu de choix
echo ==========================================
echo Choisissez le type d'encodage :
echo 1 - Encodage simple (normal audio)
echo 2 - Encodage avec le son normalisé (normalised audio)
echo ==========================================
set "choix="
set /p choix="Votre choix (1 ou 2) : "

set "ERR_COUNT=0"

REM Test : Est-ce qu'un fichier a été glissé-déposé sur le .bat ?
if "%~1"=="" (
    echo.
    echo Aucun fichier glissé détecté. Traitement de toutes les vidéos du dossier...
    for %%f in (*.mp4 *.avi *.mpeg *.webm *.mkv *.mpg *.asx *.mov *.flv *.m4v) do (
        call :process_file "%%~ff"
    )
) else (
    echo.
    echo Fichiers glissés détectés...
    for %%f in (%*) do (
        call :process_file "%%~ff"
    )
)

echo.
if "%ERR_COUNT%"=="0" (
    echo Tous les encodages sont terminés !
) else (
    echo Encodages terminés avec %ERR_COUNT% erreur^(s^).
)
pause
goto :eof

:process_file
set "FV_SRC=%~1"
set "FV_NAME=%~n1"
set "FV_TMP=%~dpn1._fvnorm_tmp.mkv"
set "FV_OUT=Encodes\%FV_NAME%.fv"

REM Ignorer nos éventuels fichiers temporaires
if /i "%FV_SRC:~-16%"=="._fvnorm_tmp.mkv" goto :eof

REM Ignorer les dossiers glissés-déposés
if exist "%FV_SRC%\" (
    echo.
    echo [IGNORE] Les dossiers ne sont pas pris en charge en glissé-déposé : "%FV_SRC%"
    goto :eof
)

if not exist "%FV_SRC%" (
    echo.
    echo [ERREUR] Fichier introuvable : "%FV_SRC%"
    set /a ERR_COUNT+=1
    goto :eof
)

if exist "%FV_OUT%" (
    echo.
    echo [INFO] Le fichier de sortie existe déjà et sera remplacé : "%FV_OUT%"
)

if "%choix%"=="2" (
    echo.
    echo Normalisation du son pour : "%FV_SRC%"
    echo.
    bin\x64\ffmpeg -y -hide_banner -v warning -stats -fflags +genpts -i "%FV_SRC%" -map 0:v:0 -map 0:a? -af loudnorm=I=-16:TP=-1.5:LRA=11 -ar 48000 -c:v copy -c:a pcm_s16le "%FV_TMP%"
    if errorlevel 1 (
        echo.
        echo [ERREUR] Échec de la normalisation FFmpeg pour : "%FV_SRC%"
        if exist "%FV_TMP%" del /f /q "%FV_TMP%"
        set /a ERR_COUNT+=1
        goto :eof
    )

    echo.
    echo Encodage en cours pour : "%FV_SRC%"
    bin\FastVideoDSEncoder.exe "%FV_TMP%" "%FV_OUT%"
    if errorlevel 1 (
        echo.
        echo [ERREUR] Échec de l'encodage pour : "%FV_SRC%"
        set /a ERR_COUNT+=1
    )
    if exist "%FV_TMP%" del /f /q "%FV_TMP%"
) else (
    echo.
    echo Encodage normal en cours pour : "%FV_SRC%"
    bin\FastVideoDSEncoder.exe "%FV_SRC%" "%FV_OUT%"
    if errorlevel 1 (
        echo.
        echo [ERREUR] Échec de l'encodage pour : "%FV_SRC%"
        set /a ERR_COUNT+=1
    )
)
goto :eof
