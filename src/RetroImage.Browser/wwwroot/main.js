import { dotnet } from './_framework/dotnet.js'

const is_browser = typeof window != "undefined";
if (!is_browser) throw new Error(`Expected to be running in a browser`);

// Called from .NET (BrowserPlatformServices) to offer a file as a download.
globalThis.retroImageDownload = (fileName, view) => {
    const bytes = view.slice(); // copy out of the .NET heap before the call returns
    const blob = new Blob([bytes], { type: "application/octet-stream" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
};

// Streaming downloads: .NET hands over pieces, which are kept as separate JS buffers
// (outside the WebAssembly heap) and joined into a Blob only at the end.
globalThis.retroImageHasNativeSavePicker = () => "showSaveFilePicker" in globalThis;
const pendingDownloads = new Map();
let nextDownloadId = 1;
globalThis.retroImageDownloadBegin = (fileName) => {
    const id = nextDownloadId++;
    pendingDownloads.set(id, { fileName, parts: [] });
    return id;
};
globalThis.retroImageDownloadAppend = (id, view) => {
    pendingDownloads.get(id).parts.push(view.slice());
};
globalThis.retroImageDownloadEnd = (id) => {
    const d = pendingDownloads.get(id);
    pendingDownloads.delete(id);
    const url = URL.createObjectURL(new Blob(d.parts, { type: "application/octet-stream" }));
    const a = document.createElement("a");
    a.href = url;
    a.download = d.fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60000);
};

const dotnetRuntime = await dotnet
    .withDiagnosticTracing(false)
    .withApplicationArgumentsFromQuery()
    .create();

const config = dotnetRuntime.getConfig();

await dotnetRuntime.runMain(config.mainAssemblyName, [globalThis.location.href]);
