#!/usr/bin/env python3
"""Install the TMDB payload guard on the tested Home Lampac module."""

import argparse
import hashlib
import os
import pathlib
import shutil
import tempfile


CONTROLLER = pathlib.Path("/opt/lampac/module/Proxy/TmdbProxy/Controller.cs")
UPSTREAM_SHA256 = "65878c745feae3cda80738c85cf6af7f3c585dc819ac9bb9f6a14fcaa36b3dc2"
MARKER = "CopyCheckedJson"


def patch(raw):
    source = raw.decode("utf-8")
    if MARKER in source:
        return raw
    if hashlib.sha256(raw).hexdigest() != UPSTREAM_SHA256:
        raise ValueError("TMDB controller revision needs compatibility check")

    callback = "        var result = await Http.BaseGetReaderAsync(\n            e => CopyStream(BodyWriter, e.stream, e.ct),"
    api_callback = """        bool validJson = false;
        var result = await Http.BaseGetReaderAsync(
            async e => { validJson = await CopyCheckedJson(BodyWriter, e.stream, e.ct); },"""
    image_callback = """        string imageType = null;
        var result = await Http.BaseGetReaderAsync(
            async e => { imageType = await CopyCheckedImage(BodyWriter, e.stream, e.ct); },"""
    if source.count(callback) != 2:
        raise ValueError("Unexpected TMDB callback layout")
    api, image = source.split("    #region IMG", 1)
    api = api.replace(callback, api_callback).replace(
        "            if (statusCode == 200)\n            {",
        """            if (statusCode == 200)
            {
                if (!validJson)
                {
                    RejectInvalidTmdbPayload(proxyManager);
                    BodyWriter.Write("{\\"success\\":false,\\"status_message\\":\\"Invalid TMDB JSON response\\"}"u8);
                    return;
                }
""", 1)
    image = image.replace(callback, image_callback).replace(
        "            if (result.response.StatusCode == HttpStatusCode.OK)\n            {",
        """            if (result.response.StatusCode == HttpStatusCode.OK)
            {
                if (imageType == null)
                {
                    RejectInvalidTmdbPayload(proxyManager);
                    return;
                }
""", 1)
    begin = image.index('            if (result.response.Content.Headers.TryGetValues("Content-Type"')
    end = image.index("\n        }\n        else", begin)
    image = image[:begin] + "            HttpContext.Response.ContentType = imageType;" + image[end:]
    image = image.replace(
        "            HttpContext.Response.Redirect(uri);",
        '            HttpContext.Response.Headers.CacheControl = "no-store";\n'
        "            HttpContext.Response.Redirect(uri);", 1)
    new = api + "    #region IMG" + image
    helpers = r'''
    void RejectInvalidTmdbPayload(ProxyManager proxyManager)
    {
        proxyManager?.Refresh();
        HttpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
        HttpContext.Response.Headers.CacheControl = "no-store";
    }

    async static Task<bool> CopyCheckedJson(IBufferWriter<byte> writer, Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var bytes = buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind is not (System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array))
                return false;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        writer.Write(bytes.Span);
        return true;
    }

    async static Task<string> CopyCheckedImage(IBufferWriter<byte> writer, Stream stream, CancellationToken ct)
    {
        var prefix = new byte[512];
        int length = await stream.ReadAtLeastAsync(prefix, prefix.Length, false, ct).ConfigureAwait(false);
        string type = TmdbImageType(prefix.AsSpan(0, length));
        if (type == null)
            return null;
        writer.Write(prefix.AsSpan(0, length));
        await CopyStream(writer, stream, ct).ConfigureAwait(false);
        return type;
    }

    static string TmdbImageType(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length >= 3 && prefix[0] == 0xff && prefix[1] == 0xd8 && prefix[2] == 0xff)
            return "image/jpeg";
        if (prefix.Length >= 8 && prefix[0] == 0x89 && prefix[1..4].SequenceEqual("PNG"u8))
            return "image/png";
        if (prefix.StartsWith("GIF87a"u8) || prefix.StartsWith("GIF89a"u8))
            return "image/gif";
        if (prefix.Length >= 12 && prefix.StartsWith("RIFF"u8) && prefix[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        if (prefix.Length >= 12 && (prefix[4..12].SequenceEqual("ftypavif"u8) || prefix[4..12].SequenceEqual("ftypavis"u8)))
            return "image/avif";
        string text = System.Text.Encoding.UTF8.GetString(prefix).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
            (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("<svg", StringComparison.OrdinalIgnoreCase) &&
             !text.Contains("<html", StringComparison.OrdinalIgnoreCase)))
            return "image/svg+xml";
        return null;
    }

'''
    anchor = "    async static Task CopyStream("
    if new.count(anchor) != 1 or new.count("RejectInvalidTmdbPayload(proxyManager);") != 2:
        raise ValueError("Incomplete TMDB guard")
    return new.replace(anchor, helpers + anchor, 1).encode("utf-8")


def apply(path, backup):
    if path.is_symlink() or not path.is_file():
        raise ValueError("TMDB controller must be a regular file")
    raw = path.read_bytes()
    updated = patch(raw)
    if updated == raw:
        return False
    stat = path.stat()
    if backup is not None:
        shutil.copy2(path, backup)
    fd, temp = tempfile.mkstemp(prefix=".tmdb-guard-", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(updated)
            stream.flush()
            os.fsync(stream.fileno())
        os.chown(temp, stat.st_uid, stat.st_gid)
        os.chmod(temp, stat.st_mode & 0o777)
        os.replace(temp, path)
    finally:
        if os.path.exists(temp):
            os.unlink(temp)
    return True


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=pathlib.Path, default=CONTROLLER)
    parser.add_argument("--backup", type=pathlib.Path)
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    if args.check:
        patch(args.source.read_bytes())
    else:
        print("TMDB payload guard applied" if apply(args.source, args.backup) else "TMDB payload guard already present")
