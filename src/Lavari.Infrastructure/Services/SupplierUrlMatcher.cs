namespace Lavari.Infrastructure.Services;

internal static class SupplierUrlMatcher
{
    public static bool Matches(string? supplierLinks, string? productUrl)
    {
        if (!TryParse(productUrl, out var product)) return false;
        foreach (var link in (supplierLinks ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParse(link, out var supplier) ||
                !string.Equals(Host(supplier), Host(product), StringComparison.OrdinalIgnoreCase) ||
                (!supplier.IsDefaultPort || !product.IsDefaultPort) &&
                (supplier.Scheme != product.Scheme || supplier.Port != product.Port))
                continue;

            var path = supplier.AbsolutePath.TrimEnd('/');
            var productPath = product.AbsolutePath;
            if (path.Length == 0 || productPath.Equals(path, StringComparison.Ordinal) ||
                productPath.StartsWith(path + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool TryParse(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var result) &&
            (result.Scheme == Uri.UriSchemeHttp || result.Scheme == Uri.UriSchemeHttps) &&
            string.IsNullOrEmpty(result.UserInfo))
        {
            uri = result;
            return true;
        }
        uri = null!;
        return false;
    }

    private static string Host(Uri uri)
        => uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..] : uri.IdnHost;
}
