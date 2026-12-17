This folder holds NuGet packages that are not on nuget.org.

Currently that is one file, downloaded automatically by build.bat from the
official Microsoft release:

  Windows.Devices.Midi2.0.99.107-preview.15.nupkg
  https://github.com/microsoft/MIDI/releases/download/inbox-preview-15/Windows.Devices.Midi2.0.99.107-preview.15.nupkg

(about 101 MB, downloaded once). Do not commit a copy of the package to
source control; build.bat re-downloads it if it is missing. The folder is
referenced as a local package source by nuget.config in the project root.
