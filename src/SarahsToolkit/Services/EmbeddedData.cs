using System;
using System.IO;
using System.Reflection;

namespace SarahsToolkit.Services
{
    public static class EmbeddedData
    {
        public static string Read(string name)
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream("Data/" + name))
            {
                if (stream == null)
                    throw new InvalidOperationException("Built-in data file missing: " + name);
                using (var reader = new StreamReader(stream))
                    return reader.ReadToEnd();
            }
        }
    }
}
