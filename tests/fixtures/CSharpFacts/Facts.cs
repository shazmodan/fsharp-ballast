namespace Fixture.Store
{
    public class Files
    {
        private readonly string first = File.ReadAllText("first");

        public Files(string path)
        {
            File.Delete(path);
        }

        public string Load(string path)
        {
            string Read() => File.ReadAllText(path);
            return Read();
        }

        public int Count(string path) => File.ReadAllLines(path).Length;

        public string Name { get; set; } = "";
    }

    public interface IUnused
    {
        string Read(string path);
    }
}

namespace Fixture.App
{
    public static class Main
    {
        public static string Title => "facts";

        public static string Run(Fixture.Store.Files files) =>
            files.Load("a");
    }
}

namespace Fixture.Abstract
{
    public abstract class Base
    {
        public static void Wipe(string path) => File.Delete(path);

        public abstract Stream Open(string path);

        public abstract int Value { get; set; }
    }

    public static class Memory
    {
        public static string Text(string line)
        {
            using var writer = new StringWriter();
            writer.WriteLine(line);
            using var stream = new MemoryStream();
            stream.WriteByte(1);
            return writer.ToString();
        }

        public static bool IsMissing(System.Exception error) => error is FileNotFoundException;
    }
}
