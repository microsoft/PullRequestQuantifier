namespace PullRequestQuantifier.Abstractions.Context
{
    using System;
    using System.IO;
    using YamlDotNet.Serialization;

    public static class ContextFactory
    {
        private static readonly string[] AllowedContextFileExtensions = { ".yaml", ".yml" };

        /// <summary>
        /// Loads a context either from a YAML file path or from raw YAML content.
        /// A value is only treated as a file path when it is a single-line path to an existing
        /// .yaml/.yml file; anything else is treated as YAML content. This prevents the method
        /// from being used to read arbitrary files from disk.
        /// </summary>
        public static Context Load(string filePathOrContent)
        {
            if (string.IsNullOrWhiteSpace(filePathOrContent))
            {
                throw new ArgumentException("Context file path or content must be provided.", nameof(filePathOrContent));
            }

            var contentYml = TryResolveContextFilePath(filePathOrContent, out var fullPath)
                ? File.ReadAllText(fullPath)
                : filePathOrContent;

            return LoadFromContent(contentYml);
        }

        /// <summary>
        /// Loads a context from a .yaml/.yml file.
        /// </summary>
        public static Context LoadFromFile(string filePath)
        {
            if (!TryResolveContextFilePath(filePath, out var fullPath))
            {
                throw new FileNotFoundException("Context file not found or not a .yaml/.yml file.", filePath);
            }

            return LoadFromContent(File.ReadAllText(fullPath));
        }

        /// <summary>
        /// Loads a context from raw YAML content.
        /// </summary>
        public static Context LoadFromContent(string contentYml)
        {
            var deserializer = new DeserializerBuilder()
                .IgnoreUnmatchedProperties()
                .Build();

            var context = deserializer.Deserialize<Context>(contentYml);

            return context.Validate();
        }

        private static bool TryResolveContextFilePath(string candidate, out string fullPath)
        {
            fullPath = null;

            if (string.IsNullOrWhiteSpace(candidate) ||
                candidate.IndexOfAny(new[] { '\r', '\n' }) >= 0 ||
                candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return false;
            }

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                return false;
            }

            var extension = Path.GetExtension(normalizedPath);
            if (Array.FindIndex(AllowedContextFileExtensions, e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase)) < 0)
            {
                return false;
            }

            if (!File.Exists(normalizedPath))
            {
                return false;
            }

            fullPath = normalizedPath;
            return true;
        }
    }
}
