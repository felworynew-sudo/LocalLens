using System.Diagnostics;
namespace LocalLens;

internal sealed partial class Live
{
    ControlPanel? panel;
    Icon? activeIcon, idleIcon;
    string lastStatus="Выключен";
    readonly string preferencePath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LocalLens","ocr.txt");

    void EditGlossary()
    {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Offline.PersonalGlossary)!);
            if(!File.Exists(Offline.PersonalGlossary))
                File.WriteAllText(Offline.PersonalGlossary,"# Английская фраза, затем Tab и перевод. После сохранения перезапустите LocalLens.\r\n# Например, уберите знак # в начале следующей строки\r\n#Resume\tПродолжить\r\n");
            Process.Start(new ProcessStartInfo("notepad.exe") {
                ArgumentList={ Offline.PersonalGlossary }
            });
        } catch(Exception e) { MessageBox.Show(e.Message,"Словарь LocalLens"); }
    }

    void SetupInteraction()
    {
        bool first=true;
        try {
            first=!File.Exists(preferencePath);
            if(!first)ocr.Checked=File.ReadAllText(preferencePath).Trim()!="off";
        }catch(IOException){}catch(UnauthorizedAccessException){}
        activeIcon=ControlPanel.MakeIcon(true);
        idleIcon=ControlPanel.MakeIcon(false);
        tray.Icon=idleIcon;
        tray.ContextMenuStrip=new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Открыть LocalLens",null,(_,_)=>OpenPanel());
        tray.ContextMenuStrip.Items.AddRange(new ToolStripItem[]{toggle,ocr,new ToolStripSeparator()});
        tray.ContextMenuStrip.Items.Add("Открыть словарь",null,(_,_)=>EditGlossary());
        tray.ContextMenuStrip.Items.Add("Выход",null,(_,_)=>ExitThread());
        ocr.CheckedChanged+=(_,_)=>{Reset();SavePreferences();RefreshPanel();};
        toggle.Click+=(_,_)=>Switch();
        tray.DoubleClick+=(_,_)=>OpenPanel();
        layer.Toggle+=Switch;
        if(first || !layer.Registered)Post(()=>{OpenPanel();SavePreferences();});
        else tray.ShowBalloonTip(2200,"LocalLens · "+TrayPairShort(),"Ctrl + Alt + Shift + T — включить перевод.",ToolTipIcon.Info);
    }

    void SavePreferences()
    {
        try{
            Directory.CreateDirectory(Path.GetDirectoryName(preferencePath)!);
            File.WriteAllText(preferencePath,ocr.Checked?"on":"off");
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    void OpenPanel()
    {
        if(disposed)return;
        if(panel==null||panel.IsDisposed)
            panel=new ControlPanel(layer.Registered,tick.Enabled&&!closing,ocr.Checked,
                ()=>{panel?.Hide();Switch();},value=>ocr.Checked=value,EditGlossary,
                sourceSetting,targetSetting,(source,target)=>ApplyLanguageSettings(source,target));
        if(!panel.Visible)panel.Show();
        RefreshPanel();
        panel.Activate();
    }
    void RefreshPanel()
    {
        if(panel is {IsDisposed:false,Visible:true})
            panel.RefreshState(tick.Enabled&&!closing,ocr.Checked,lastStatus);
    }
    void DisposeInteraction()
    {
        panel?.Dispose();idleIcon?.Dispose();activeIcon?.Dispose();
    }
}
