// The whole program reads and writes the workspace through these types. For ordinary paths they do exactly
// what System.IO does; for paths of the connected server they ask the server.
global using Directory = Win11DesktopApp.Services.WorkspaceDirectory;
global using File = Win11DesktopApp.Services.WorkspaceFile;
global using FileInfo = Win11DesktopApp.Services.WorkspaceFileInfo;
global using FileStream = Win11DesktopApp.Services.WorkspaceFileStream;
