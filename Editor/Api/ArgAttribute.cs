using System;

namespace EnOps
{
    [AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
    public sealed class ArgAttribute : Attribute
    {
        public int Pos { get; set; } = -1;
        public string Name { get; set; }
        public string Help { get; set; }
    }
}
