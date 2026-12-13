@echo off
rem Builds assets\maps-engine\hid.dll. Needs Visual Studio 2022 with C++.
pushd "%~dp0"
python generate.py || exit /b 1
set "VSW=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%v in (`"%VSW%" -latest -property installationPath`) do call "%%v\VC\Auxiliary\Build\vcvars64.bat" >nul
if not exist obj mkdir obj
ml64 /nologo /c /Foobj\stubs.obj stubs.asm >nul || exit /b 1
cl /nologo /O1 /MT /LD /EHsc /Foobj\ hid_proxy.cpp obj\stubs.obj /Fe..\assets\maps-engine\hid.dll /link /DEF:hid.def /IMPLIB:obj\hid.lib || exit /b 1
cl /nologo /O1 /MT /LD /EHsc /std:c++17 /utf-8 /DNOMINMAX /DWIN32_LEAN_AND_MEAN /D_CRT_SECURE_NO_WARNINGS /DVICEHOOK_SHIM /I..\..\Leonix-multiplayer\src /Foobj\ switch.cpp /Fe..\assets\maps-engine\lxswitch.dll /link /IMPLIB:obj\lxswitch.lib || exit /b 1
popd
