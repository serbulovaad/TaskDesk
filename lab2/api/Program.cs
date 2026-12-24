using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddAuthentication(BearerTokenDefaults.AuthenticationScheme).AddBearerToken();
builder.Services.AddAuthorization();
builder.Services.AddSingleton<Store>();
var app = builder.Build();
app.UseAuthentication();
// При удалении сотрудника или смене пароля старый токен теряет доступ.
app.Use(async (context,next) => {
    var user=context.User;
    if(user.Identity?.IsAuthenticated==true){
        var id=user.FindFirstValue(ClaimTypes.NameIdentifier);
        var data=context.RequestServices.GetRequiredService<Store>().Records;
        var employee=user.IsInRole("admin")?data.Manager:data.Employees
            .Find(e=>e.Id.ToString()==id);
        if(employee?.Hash==null || employee.Version!=user.FindFirstValue("version")){
            context.Response.StatusCode=401;
            return;
        }
    }
    await next();
});
app.UseAuthorization();
app.MapControllers();
app.MapGet("/", () => Results.Ok(new { service = "TaskDesk API", status = "ok" }));
app.Run("http://127.0.0.1:5187");

public record PasswordChange(string Current,string Replacement);
public record Login(string Username, string Password);
[ApiController, Route("api/auth")]
public class AuthController(Store store) : ControllerBase
{
    [HttpPost]
    public IActionResult Enter(Login input)
    {
        var login=input.Username.Trim().ToLowerInvariant();
        var data=store.Records;
        var admin=login=="admin";
        var e=admin?data.Manager:data.Employees.Find(x=>x.Username==login);
        if(e?.Hash==null || !e.Matches(input.Password)) return Unauthorized();
        var identity = new ClaimsIdentity(new[] {
            new Claim(ClaimTypes.Name,login),
            new Claim(ClaimTypes.Role,admin?"admin":"staff"),
            new Claim(ClaimTypes.NameIdentifier,admin?"0":e!.Id.ToString()),
            new Claim("version",e.Version!)
        }, BearerTokenDefaults.AuthenticationScheme);
        return SignIn(new ClaimsPrincipal(identity),BearerTokenDefaults.AuthenticationScheme);
    }
    [Authorize,HttpPost("password")]
    public IActionResult ChangePassword(PasswordChange input) {
        lock(store) {
            var d=store.Copy();
            var id=int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var e=id==0?d.Manager:d.Employees.Find(x=>x.Id==id);
            if(e==null || e.Version!=User.FindFirstValue("version")) return Unauthorized();
            if(!e.Matches(input.Current)) return BadRequest("Неверный текущий пароль.");
            if(string.IsNullOrWhiteSpace(input.Replacement) || input.Replacement.Length is <4 or >128
                || input.Current==input.Replacement) return BadRequest("Укажите другой пароль длиной от 4 до 128 символов.");
            var changed=e.WithAccess(e.Username!,input.Replacement);
            if(id==0) d.Manager=changed;
            else d.Employees[d.Employees.IndexOf(e)]=changed;
            store.Save(d);
            return NoContent();
        }
    }
    [Authorize,HttpGet]
    public object Me() {
        var id=int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        return new {id,admin=User.IsInRole("admin"),
            name=id==0?"Алексей Сергеевич Миронов":store.Records.Employees.Find(e=>e.Id==id)?.Name};
    }
}

public record Employee(int Id,string Name,string? Username=null,string? Hash=null,string? Version=null) {
    public bool Matches(string password) => Hash!=null && new PasswordHasher<Employee>()
        .VerifyHashedPassword(this,Hash,password)!=PasswordVerificationResult.Failed;
    public Employee WithAccess(string login,string password) => this with {
        Username=login, Hash=new PasswordHasher<Employee>().HashPassword(this,password),
        Version=Guid.NewGuid().ToString()
    };
    public int Load(IEnumerable<WorkItem> tasks) => tasks.Count(t=>t.EmployeeId==Id && !t.Done);
}
public record Project(int Id,string Name,DateOnly? Deadline=null) {
    public int Progress(IEnumerable<WorkItem> tasks) {
        var list=tasks.Where(t=>t.ProjectId==Id).ToList();
        return list.Count==0 ? 0 : 100*list.Count(t=>t.Done)/list.Count;
    }
}
public record WorkItem(int Id,string Name,int EmployeeId,int ProjectId,DateOnly Due,string Status,string Priority="Средний",string Description="") {
    public bool Done => Status=="Готово";
    public bool Late => !Done && Due<DateOnly.FromDateTime(DateTime.Today);
}
public class Data {
    static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);
    public Employee Manager {get;set;}=new(0,"Алексей Сергеевич Миронов");
    public int Schema {get;set;}
    public List<Employee> Employees {get;set;} = [new(1,"Анна Белова"),new(2,"Марк Волков"),new(3,"Ирина Орлова")];
    public List<Project> Projects {get;set;} = [new(1,"Сайт компании",Today.AddDays(6)),new(2,"Офисный переезд",Today.AddDays(10))];
    public List<WorkItem> Tasks {get;set;} = [
        new(1,"Согласовать макет главной",1,1,Today.AddDays(-2),"В работе","Высокий","Собрать замечания команды к макету, согласовать правки с дизайнером и отправить итоговый вариант руководителю."),
        new(2,"Подготовить тексты для сайта",2,1,Today.AddDays(3),"В плане"),
        new(3,"Проверить форму заявки",1,1,Today.AddDays(4),"В плане"),
        new(4,"Заказать пропуска",3,2,Today,"Готово"),
        new(5,"Обновить адрес в справочнике",1,2,Today.AddDays(7),"В работе","Низкий","Обновить адрес и схему проезда в карточке компании."),
        new(6,"Составить схему рассадки",2,2,Today.AddDays(1),"В работе","Высокий","Отметить рабочие места отделов и согласовать расположение переговорной.")];
    public int Next {get;set;}=7;
}
public class Store {
    private static readonly string FileName=Path.Combine(AppContext.BaseDirectory,"tasks.json");
    public Data Records {get;private set;}=File.Exists(FileName)
        ? JsonSerializer.Deserialize<Data>(File.ReadAllText(FileName))! : new();
    public Store() {
        if(Records.Schema>=2) return;
        Records.Manager=Records.Manager.WithAccess("admin","admin");
        if(Records.Schema==0) {
        // Прежние файлы могут содержать удалённых или переименованных сотрудников.
        var logins=new Dictionary<int,string>{{1,"anna"},{2,"mark"},{3,"irina"}};
        Records.Employees=Records.Employees.Select(e=>logins.TryGetValue(e.Id,out var login)
            ? e.WithAccess(login,login) : e).ToList();
        }
        Records.Schema=2;
        Save(Records);
    }
    public Data Copy()=>JsonSerializer.Deserialize<Data>(JsonSerializer.Serialize(Records))!;
    public void Save(Data data) {
        File.WriteAllText(FileName+".tmp",JsonSerializer.Serialize(data));
        File.Move(FileName+".tmp",FileName,true);
        Records=data;
    }
}
