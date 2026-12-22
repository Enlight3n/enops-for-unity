using System;

namespace EnOps
{
    public enum ThreadAffinity
    {
        Main = 0,
        Any = 1
    }

    public enum PlayModeGate
    {
        Any = 0,
        Edit = 1,
        Play = 2
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class CliCommandAttribute : Attribute
    {
        public string Name { get; }
        public string Summary { get; set; } = string.Empty;
        public bool Mutates { get; set; }
        public ThreadAffinity Thread { get; set; } = ThreadAffinity.Main;
        public bool Reload { get; set; }
        public PlayModeGate PlayMode { get; set; } = PlayModeGate.Any;
        public bool Gate { get; set; }
        public bool Internal { get; set; }

        public CliCommandAttribute(string name)
        {
            Name = (name ?? string.Empty).Trim();
        }
    }
}
