using CloudInlet.Core.Connectors;

internal static class ConnectorTemplate
{
    internal static ConnectorManifest Read(string path)
    {
        var manifest = ConnectorFormat.Parse<ConnectorManifest>(File.ReadAllBytes(path));
        if (!manifest.Files.Remove("logo.png", out var placeholder)) return manifest;
        if (placeholder != "" || manifest.LogoPng is not null)
            throw new InvalidDataException("Declare logo.png once in the source template with an empty digest.");

        var logo = new FileInfo(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "logo.png"));
        if (!logo.Exists || logo.Attributes.HasFlag(FileAttributes.ReparsePoint) || logo.Length is <= 0 or > ConnectorArtwork.MaxBytes)
            throw new InvalidDataException("Expected a connector-owned logo.png up to 32 KiB beside the source template.");
        // The signed manifest travels in both the catalog and the pack, including private offline imports.
        return manifest with { LogoPng = File.ReadAllBytes(logo.FullName) };
    }
}
