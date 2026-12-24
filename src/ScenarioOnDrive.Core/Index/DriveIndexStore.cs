using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Index
{
    public sealed class DriveIndexStore
    {
        private readonly string _filePath;

        public DriveIndexStore(string filePath)
        {
            _filePath = filePath;
        }

        public DriveIndex Load()
        {
            DriveIndexData data = JsonFileStore.LoadOrDefault(_filePath, () => new DriveIndexData());
            return new DriveIndex(data);
        }

        public void Save(DriveIndex index)
        {
            JsonFileStore.SaveAtomic(_filePath, index.Data);
        }
    }
}
