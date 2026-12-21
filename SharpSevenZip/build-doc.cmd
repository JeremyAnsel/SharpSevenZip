@echo off
setlocal

cd "%~dp0"

dotnet tool update docfx --tool-path packages --version 2.81.0

rem packages\docfx init -q -o Documentation
packages\docfx Documentation\docfx.json

