using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI.Xaml.Controls;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class GlobalSearchPage : DetailPage
    {
        protected override Task BuildAsync()
        {
            Title("全局搜索","工作区");
            var query=Field("搜索档案、会话正文与记忆（空格分词，同时包含）","");
            var scope=Choice("范围",new[]{"全部","档案","会话","记忆"},"全部");
            var profileNames=new System.Collections.Generic.List<string>{"全部档案"};
            var profileIds=new System.Collections.Generic.List<string>{""};
            foreach(var p in W.Profiles){profileNames.Add(p.Name);profileIds.Add(p.Id);}
            var profile=Choice("档案",profileNames.ToArray(),"全部档案");
            var results=new StackPanel();Body.Children.Add(results);
            const int pageSize=50;
            int offset=0;
            bool loading=false;
            string lastQuery=null;
            string lastFilter=null;

            Action<WorkspaceSearchHit> addHit = delegate(WorkspaceSearchHit item)
            {
                var panel=new StackPanel();
                panel.Children.Add(new TextBlock { Text=item.Title,TextWrapping=Windows.UI.Xaml.TextWrapping.Wrap,FontSize=15 });
                string kind = item.MessageIndex >= 0 ? "消息定位" : item.Kind;
                panel.Children.Add(new TextBlock { Text=kind+" · "+item.Preview,TextWrapping=Windows.UI.Xaml.TextWrapping.Wrap,FontSize=12,Foreground=Brush("MidBrush") });
                var row=new Button { Content=panel,HorizontalAlignment=Windows.UI.Xaml.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment=Windows.UI.Xaml.HorizontalAlignment.Stretch,MinHeight=56,Background=Brush("BgBrush") };
                row.Click+=async delegate { await Safe(async delegate {
                    Context.Profile=W.FindProfile(item.ProfileId);Context.Conversation=null;
                    if(item.Kind=="profile")Go<ProfilePage>();
                    else if(item.Kind=="conversation") {
                        RequireIdle();var conversation=await W.LoadConversationAsync(Context.Profile.Slug,item.Id);
                        Context.HighlightMessageId=item.MessageId ?? "";
                        await Context.OpenChat(Context.Profile,conversation);
                    } else {
                        var memory=new MemoryService(S.Files,S.Log,S.Clock,S.Embedder);
                        if(Context.Profile!=null)await memory.LoadAsync(Context.Profile.Slug);
                        await memory.LoadGlobalAsync(true);
                        var found=memory.Find(item.Id,item.Kind=="global-memory"?MemoryScope.Global:MemoryScope.Profile);
                        if(found==null)throw new InvalidOperationException("此记忆已不存在。");
                        Go<MemoryEditorPage>(null,new MemoryEditContext { Memory=memory,Item=found });
                    }
                }); };
                results.Children.Add(row);
            };

            Func<bool,Task> run = async delegate(bool append)
            {
                if(loading)return;
                loading=true;
                try
                {
                    string q=Required(query);
                    int profileIndex=Math.Max(0,profile.SelectedIndex);
                    string filterKey=scope.SelectedIndex+":"+profileIndex;
                    if(!append || lastQuery!=q || lastFilter!=filterKey)
                    {
                        results.Children.Clear();
                        offset=0;
                        lastQuery=q;
                        lastFilter=filterKey;
                    }
                    string[] scopes={"","profile","conversation","memory"};
                    var filter=new WorkspaceSearchFilter
                    {
                        Scope=scopes[Math.Max(0,Math.Min(scopes.Length-1,scope.SelectedIndex))],
                        ProfileId=profileIndex>=0&&profileIndex<profileIds.Count?profileIds[profileIndex]:""
                    };
                    var hits=await W.Search.SearchAsync(q,Lifetime.Token,offset,pageSize,filter);
                    if(hits.Count==0)
                    {
                        Status.Text=append?"没有更多结果。":"没有匹配的结果。";
                        return;
                    }
                    foreach(var hit in hits)addHit(hit);
                    offset+=hits.Count;
                    Status.Text=offset+" 项结果"+(hits.Count==pageSize?"（可继续加载）":"");
                }
                finally { loading=false; }
            };

            Command("搜索",Symbol.Find,delegate { return run(false); });
            Command("加载更多",Symbol.Find,delegate { return run(true); },true);
            return Task.CompletedTask;
        }
    }
}
