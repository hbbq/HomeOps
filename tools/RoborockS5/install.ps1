param(
    [string] $PythonPath = "python.exe",
    [string] $VenvPath = (Join-Path $env:LOCALAPPDATA "HomeOps/RoborockS5/venv")
)

$ErrorActionPreference = "Stop"

& $PythonPath -I -B -c "import sys; sys.exit(sys.platform != 'win32' or sys.version_info[:2] != (3, 11))"
if ($LASTEXITCODE -ne 0) {
    throw "Select a Windows Python 3.11 executable with -PythonPath."
}

$venvPython = Join-Path $VenvPath "Scripts/python.exe"
if (!(Test-Path -LiteralPath $venvPython -PathType Leaf)) {
    & $PythonPath -I -B -m venv $VenvPath
    if ($LASTEXITCODE -ne 0) {
        throw "Could not create the Roborock virtual environment."
    }
}

& $venvPython -I -B -c "import sys; sys.exit(sys.version_info[:2] != (3, 11))"
if ($LASTEXITCODE -ne 0) {
    throw "Select a new -VenvPath or one containing a Python 3.11 virtual environment."
}

& $venvPython -I -B -m pip install -r (Join-Path $PSScriptRoot "requirements.txt")
if ($LASTEXITCODE -ne 0) {
    throw "Could not install the Roborock runtime dependencies."
}

# python-miio declares netifaces. Install it after its dependencies so pip keeps the
# Windows-compatible netifaces-plus distribution that supplies the same module.
& $venvPython -I -B -m pip install --no-deps "python-miio==0.5.12"
if ($LASTEXITCODE -ne 0) {
    throw "Could not install the Roborock MiIO client."
}

& $venvPython -I -B -c "import netifaces, requests, win32crypt; from Crypto.Cipher import ARC4; from miio import RoborockVacuum; from vacuum_map_parser_roborock.map_data_parser import RoborockMapDataParser"
if ($LASTEXITCODE -ne 0) {
    throw "Could not load the Roborock runtime dependencies."
}

(Resolve-Path -LiteralPath $venvPython).Path
