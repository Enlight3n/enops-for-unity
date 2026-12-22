using System;

namespace GameObjectOps
{
    public enum TargetKind
    {
        None = 0,
        Asset = 1,
        Scene = 2,
        Stage = 3,
        Play = 4,
        Importer = 5,
        Settings = 6,
        Guid = 7,
        GlobalId = 8,
        Builtin = 9
    }

    public readonly struct TargetUri : IEquatable<TargetUri>
    {
        public string Raw { get; }
        public TargetKind Kind { get; }
        public string SceneName { get; }
        public string Path { get; }
        public string SubPath { get; }
        public string ComponentSpec { get; }

        public bool IsEmpty => Kind == TargetKind.None || string.IsNullOrWhiteSpace(Raw);

        public TargetUri(string raw, TargetKind kind, string sceneName, string path, string subPath, string componentSpec)
        {
            Raw = raw ?? string.Empty;
            Kind = kind;
            SceneName = sceneName ?? string.Empty;
            Path = path ?? string.Empty;
            SubPath = subPath ?? string.Empty;
            ComponentSpec = componentSpec ?? string.Empty;
        }

        public static TargetUri Parse(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return default;

            var trimmed = input.Trim();
            string body = trimmed;
            TargetKind kind;

            if (StartsWithPrefix(trimmed, "scene:", out body))
                kind = TargetKind.Scene;
            else if (StartsWithPrefix(trimmed, "stage:", out body))
                kind = TargetKind.Stage;
            else if (StartsWithPrefix(trimmed, "play:", out body))
                kind = TargetKind.Play;
            else if (StartsWithPrefix(trimmed, "importer:", out body))
                kind = TargetKind.Importer;
            else if (StartsWithPrefix(trimmed, "settings:", out body))
                kind = TargetKind.Settings;
            else if (StartsWithPrefix(trimmed, "guid:", out body))
                kind = TargetKind.Guid;
            else if (StartsWithPrefix(trimmed, "gid:", out body))
                kind = TargetKind.GlobalId;
            else if (StartsWithPrefix(trimmed, "builtin:", out body))
                kind = TargetKind.Builtin;
            else if (StartsWithPrefix(trimmed, "asset:", out body))
                kind = TargetKind.Asset;
            else if (trimmed.StartsWith("GlobalObjectId_V1-", StringComparison.Ordinal))
            {
                kind = TargetKind.GlobalId;
                body = trimmed;
            }
            else if (trimmed.StartsWith("/", StringComparison.Ordinal))
            {
                kind = UnityEditor.EditorApplication.isPlaying ? TargetKind.Play : TargetKind.Scene;
                body = trimmed;
            }
            else if (trimmed.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                     || trimmed.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                     || trimmed.Equals("Assets", StringComparison.OrdinalIgnoreCase))
            {
                kind = TargetKind.Asset;
                body = trimmed;
            }
            else
            {
                // Treat bare hierarchy path like "Canvas/HUD" as scene (or play during PlayMode).
                kind = UnityEditor.EditorApplication.isPlaying ? TargetKind.Play : TargetKind.Scene;
                body = "/" + trimmed;
            }

            SplitFragmentAndComponent(kind, body, out var mainPath, out var subPath, out var compSpec);
            string sceneName = string.Empty;

            if ((kind == TargetKind.Scene || kind == TargetKind.Play)
                && !string.IsNullOrEmpty(mainPath)
                && !mainPath.StartsWith("/", StringComparison.Ordinal))
            {
                var slash = mainPath.IndexOf('/');
                if (slash > 0)
                {
                    sceneName = mainPath.Substring(0, slash);
                    mainPath = mainPath.Substring(slash);
                }
                else
                {
                    sceneName = mainPath;
                    mainPath = "/";
                }
            }

            return new TargetUri(trimmed, kind, sceneName, mainPath, subPath, compSpec);
        }

        private static bool StartsWithPrefix(string text, string prefix, out string remainder)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                remainder = text.Substring(prefix.Length).Trim();
                return true;
            }

            remainder = text;
            return false;
        }

        private static void SplitFragmentAndComponent(
            TargetKind kind,
            string body,
            out string mainPath,
            out string subPath,
            out string compSpec)
        {
            subPath = string.Empty;
            compSpec = string.Empty;

            if (kind == TargetKind.GlobalId || kind == TargetKind.Guid || kind == TargetKind.Settings || kind == TargetKind.Builtin)
            {
                mainPath = body;
                return;
            }

            var hashIndex = body.IndexOf('#');
            if (hashIndex < 0)
            {
                mainPath = body;
                return;
            }

            mainPath = body.Substring(0, hashIndex);
            var fragment = body.Substring(hashIndex + 1);

            if (kind == TargetKind.Asset)
            {
                // Assets/UI/HUD.prefab#Header/Title#Image or Assets/UI/HUD.prefab#Header/Title
                var secondHash = fragment.IndexOf('#');
                if (secondHash >= 0)
                {
                    subPath = fragment.Substring(0, secondHash);
                    compSpec = fragment.Substring(secondHash + 1);
                }
                else
                {
                    subPath = fragment;
                }
            }
            else
            {
                compSpec = fragment;
            }
        }

        public override string ToString() => Raw;

        public bool Equals(TargetUri other) => string.Equals(Raw, other.Raw, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is TargetUri other && Equals(other);

        public override int GetHashCode() => Raw != null ? StringComparer.Ordinal.GetHashCode(Raw) : 0;
    }
}
