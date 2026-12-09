namespace Dorc.TerraformRunner.CodeSources
{
    public static class DirectoryTreeCopy
    {
        public static async Task CopyAsync(string sourceDir, string destDir, CancellationToken cancellationToken)
        {
            // Reject parent-directory segments in raw inputs before they
            // reach Directory.*/Path.* APIs. Redundant with the
            // canonicalisation below, but keeps the contract explicit and
            // satisfies SAST heuristics that don't model GetFullPath as
            // sanitisation.
            if (sourceDir.Contains("..") || destDir.Contains(".."))
            {
                throw new ArgumentException("paths must not contain parent-directory segments");
            }

            // Canonicalize at the entry point so any '..' segments in the
            // caller's input are resolved before they reach Directory.* APIs.
            // Defence-in-depth: callers are already trusted, but this prevents
            // a future, less-careful caller from accidentally introducing a
            // path-traversal source.
            var canonicalSource = Path.GetFullPath(sourceDir);
            var canonicalDest = Path.GetFullPath(destDir);
            RejectReparsePointsInPathAncestors(canonicalSource);
            RejectIfReparsePoint(canonicalSource);
            await CopyCanonicalisedAsync(canonicalSource, canonicalDest, cancellationToken);
        }

        /// <summary>
        /// Walks every existing path component from the filesystem root down to
        /// <paramref name="path"/> (inclusive) and throws if any component is a reparse point
        /// (symlink, junction, mount point). Call before <see cref="Directory.Exists"/> or
        /// <see cref="File.Exists"/> so an ancestor symlink cannot silently redirect file access
        /// to an unlisted host.
        /// </summary>
        public static void RejectReparsePointsInPathAncestors(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var canonical = Path.GetFullPath(path);
            var root = Path.GetPathRoot(canonical);
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var remainder = canonical[root.Length..].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(remainder))
            {
                return;
            }

            var segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            var current = root;
            foreach (var segment in segments)
            {
                current = Path.Join(current, segment);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    break;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException(
                        $"Refusing to traverse reparse point '{current}' in artifact/source path.");
                }
            }
        }

        private static void RejectIfReparsePoint(string entryPath)
        {
            var attributes = File.GetAttributes(entryPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to copy reparse point '{entryPath}' from artifact/source directory.");
            }
        }

        private static async Task CopyCanonicalisedAsync(string sourceDir, string destDir, CancellationToken cancellationToken)
        {
            RejectIfReparsePoint(sourceDir);

            if (!Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            foreach (var file in Directory.GetFiles(sourceDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                RejectIfReparsePoint(file);
                var fileName = Path.GetFileName(file);
                if (Path.IsPathRooted(fileName))
                {
                    throw new InvalidOperationException(
                        $"GetFileName returned a rooted path: '{fileName}'. Refusing to combine.");
                }
                var destFile = Path.Join(destDir, fileName);
                File.Copy(file, destFile, true);
            }

            foreach (var directory in Directory.GetDirectories(sourceDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                RejectIfReparsePoint(directory);
                var dirName = Path.GetFileName(directory);
                if (Path.IsPathRooted(dirName))
                {
                    throw new InvalidOperationException(
                        $"GetFileName returned a rooted path: '{dirName}'. Refusing to combine.");
                }
                var destSubDir = Path.Join(destDir, dirName);
                await CopyCanonicalisedAsync(directory, destSubDir, cancellationToken);
            }
        }
    }
}
