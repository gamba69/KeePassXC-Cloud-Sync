using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace KeyPassXCCloudSync;

internal sealed partial class ShellWindow : Window
{
    private Control BuildUsbBackupSettings()
    {
        var panel=Column(9);
        panel.Children.Add(Text("Резервное копирование на USB",16,true));
        var enabled=new CheckBox{Content=UiLang.T("Автоматически копировать KDBX на носитель"),IsChecked=_draft.UsbBackup.Enabled};
        enabled.IsCheckedChanged+=(_,_)=>
        {
            if(enabled.IsChecked==true && _draft.UsbBackup.VolumeSerial.Length==0)
            {
                enabled.IsChecked=false;
                ShowProblem("Резервное копирование на USB",UiLang.T("Сначала выберите резервный носитель."));
                return;
            }
            _draft.UsbBackup=_draft.UsbBackup with{Enabled=enabled.IsChecked==true};
        };
        panel.Children.Add(enabled);
        var settings=_draft.UsbBackup;
        var label=settings.VolumeSerial.Length==0?UiLang.T("Носитель не выбран"):
            settings.VolumeLabel+" · "+settings.VolumeSerial+" / "+settings.Folder;
        var row=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};
        var display=UiKit.Input(label);display.IsReadOnly=true;
        row.Children.Add(display);
        row.Children.Add(GridButton("Выбрать…",1,()=>_=ChooseUsbBackupFolderAsync()));
        panel.Children.Add(UiKit.Field("Папка на носителе",row));
        panel.Children.Add(NumberInput(settings.IntervalDays,n=>_draft.UsbBackup=_draft.UsbBackup with{IntervalDays=n},
            "Минимальный интервал копирования, дней",1,3650));
        panel.Children.Add(NumberInput(settings.KeepCopies,n=>_draft.UsbBackup=_draft.UsbBackup with{KeepCopies=n},
            "Хранить последние резервные копии USB",1,999));
        panel.Children.Add(Muted("Копирование выполняется при подключении выбранного носителя, даже если синхронизация выключена.",11));
        return panel;
    }

    private async Task ChooseUsbBackupFolderAsync()
    {
        try
        {
            var found=await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions{
                Title=UiLang.T("Выберите папку на резервном носителе"),AllowMultiple=false});
            if(found.Count==0 || found[0].TryGetLocalPath() is not {Length:>0} path)return;
            var full=Path.GetFullPath(path);
            var root=Path.GetPathRoot(full);
            var volumes=PlatformServices.Current.BackupVolumes;
            var volume=root is null || volumes is null?null:await Task.Run(()=>volumes.Read(root));
            if(volume is null)
            {
                ShowProblem("Резервное копирование на USB",UiLang.T("Выберите доступный локальный диск с серийным номером тома."));
                return;
            }
            var relative=Path.GetRelativePath(volume.Root,full).Replace('\\','/');
            var selection=_draft.UsbBackup with{VolumeSerial=volume.Serial,VolumeLabel=volume.Label,Folder=relative};
            selection.Validate();
            _draft.UsbBackup=selection;
            RefreshCurrentPage();
        }
        catch(Exception ex){ShowProblem("Резервное копирование на USB",ex.Message);}
    }
}
