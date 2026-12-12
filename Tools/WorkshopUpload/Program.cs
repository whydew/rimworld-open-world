using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Steamworks;

// Usage: WorkshopUpload <modFolder> <descriptionFile> <changeNote> [galleryImage...]
// Creates the item when <modFolder>/About/PublishedFileId.txt is missing, otherwise updates it.
// Gallery images are only added when the item is created, so updates don't duplicate them.
static class Program
{
    static readonly AppId_t RimWorld = new(294100);
    static readonly PublishedFileId_t Harmony = new(2009463077);

    static int Main(string[] args)
    {
        if (args.Length < 3) { Console.Error.WriteLine("usage: WorkshopUpload <modFolder> <descriptionFile> <changeNote> [galleryImage...]"); return 2; }
        string folder = Path.GetFullPath(args[0]);
        string description = File.ReadAllText(args[1]);
        string changeNote = args[2];
        string idFile = Path.Combine(folder, "About", "PublishedFileId.txt");

        if (!SteamAPI.Init()) { Console.Error.WriteLine("SteamAPI.Init failed: is Steam running and logged in?"); return 1; }
        try
        {
            bool created = false;
            PublishedFileId_t id;
            if (File.Exists(idFile))
                id = new PublishedFileId_t(ulong.Parse(File.ReadAllText(idFile).Trim()));
            else
            {
                var create = Wait<CreateItemResult_t>(SteamUGC.CreateItem(RimWorld, EWorkshopFileType.k_EWorkshopFileTypeCommunity));
                if (create.m_eResult != EResult.k_EResultOK) { Console.Error.WriteLine($"CreateItem failed: {create.m_eResult}"); return 1; }
                if (create.m_bUserNeedsToAcceptWorkshopLegalAgreement) Console.WriteLine("NOTE: accept the Steam Workshop legal agreement or the item stays hidden.");
                id = create.m_nPublishedFileId;
                File.WriteAllText(idFile, id.m_PublishedFileId.ToString());
                created = true;
                Console.WriteLine($"Created item {id}");
            }

            var h = SteamUGC.StartItemUpdate(RimWorld, id);
            SteamUGC.SetItemTitle(h, "Open World");
            SteamUGC.SetItemDescription(h, description);
            SteamUGC.SetItemContent(h, folder);
            SteamUGC.SetItemPreview(h, Path.Combine(folder, "About", "Preview.png"));
            SteamUGC.SetItemTags(h, new List<string> { "Mod", "1.7" });
            if (created)
            {
                SteamUGC.SetItemVisibility(h, ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPublic);
                for (int i = 3; i < args.Length; i++)
                    SteamUGC.AddItemPreviewFile(h, Path.GetFullPath(args[i]), EItemPreviewType.k_EItemPreviewType_Image);
            }

            var submit = Wait<SubmitItemUpdateResult_t>(SteamUGC.SubmitItemUpdate(h, changeNote), h);
            if (submit.m_eResult != EResult.k_EResultOK) { Console.Error.WriteLine($"SubmitItemUpdate failed: {submit.m_eResult}"); return 1; }
            if (submit.m_bUserNeedsToAcceptWorkshopLegalAgreement) Console.WriteLine("NOTE: accept the Steam Workshop legal agreement or the item stays hidden.");

            if (created)
            {
                var dep = Wait<AddUGCDependencyResult_t>(SteamUGC.AddDependency(id, Harmony));
                Console.WriteLine($"Harmony dependency: {dep.m_eResult}");
            }
            Console.WriteLine($"Published https://steamcommunity.com/sharedfiles/filedetails/?id={id}");
            return 0;
        }
        finally { SteamAPI.Shutdown(); }
    }

    static T Wait<T>(SteamAPICall_t call, UGCUpdateHandle_t? progress = null) where T : struct
    {
        T result = default;
        bool done = false;
        var cr = CallResult<T>.Create((r, ioFailure) =>
        {
            if (ioFailure) throw new IOException($"{typeof(T).Name}: IO failure");
            result = r; done = true;
        });
        cr.Set(call);
        var last = DateTime.MinValue;
        while (!done)
        {
            SteamAPI.RunCallbacks();
            if (progress.HasValue && DateTime.Now - last > TimeSpan.FromSeconds(2))
            {
                var status = SteamUGC.GetItemUpdateProgress(progress.Value, out ulong sent, out ulong total);
                Console.WriteLine($"  {status} {sent}/{total}");
                last = DateTime.Now;
            }
            Thread.Sleep(100);
        }
        return result;
    }
}
