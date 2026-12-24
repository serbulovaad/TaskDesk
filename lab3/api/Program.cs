using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

// Регистрация служб Web API
var builder = WebApplication.CreateBuilder(args);

// Поддержка контроллеров и привязки полей JSON к параметрам методов.
builder.Services.AddControllers();
// При входе сервер выдаёт токен. В следующих запросах он приходит в заголовке Authorization.
builder.Services.AddAuthentication(BearerTokenDefaults.AuthenticationScheme).AddBearerToken();

// Проверка прав по атрибутам и ролям, указанным в контроллерах.
builder.Services.AddAuthorization();
// Все контроллеры работают с одним экземпляром Store до остановки сервера.
builder.Services.AddSingleton<Store>();

// Создание приложения и настройка порядка обработки HTTP-запросов
var app = builder.Build();
// Для адреса / клиент получает стартовую страницу Angular из wwwroot.
app.UseDefaultFiles();
app.UseStaticFiles();
// По токену из запроса ASP.NET Core заполняет context.User.
app.UseAuthentication();
// При удалении сотрудника или смене пароля старый токен теряет доступ.
app.Use(async (context,next) => {
    var user=context.User;
    if(user.Identity?.IsAuthenticated==true){
        // По ID из токена находится текущая запись пользователя в Store.
        var id=user.FindFirstValue(ClaimTypes.NameIdentifier);
        var data=context.RequestServices.GetRequiredService<Store>().Records;
        var employee=user.IsInRole("admin")?data.Manager:data.Employees
            .Find(e=>e.Id.ToString()==id);
        // Версия в токене остаётся прежней даже после смены пароля в хранилище.
        if(employee?.Hash==null || employee.Version!=user.FindFirstValue("version")){
            // Ответ 401 завершает запрос до вызова контроллера.
            context.Response.StatusCode=401;
            return;
        }
    }
    // Дальше запрос проходит проверку прав для выбранного маршрута.
    await next();
});
// Здесь проверяются требования [Authorize] для выбранного маршрута.
app.UseAuthorization();
// Адрес и HTTP-метод каждого действия задаются атрибутами контроллера.
app.MapControllers();
// При прямом переходе на /tasks маршрут в браузере разберёт Angular.
app.MapFallbackToFile("index.html");

// Запуск HTTP-сервера на локальном порту 5187.
app.Run("http://127.0.0.1:5187");

// Данные для входа и смены пароля
// Поля этих двух записей соответствуют JSON в теле запросов смены пароля и входа.
public record PasswordChange(string Current,string Replacement);
public record Login(string Username, string Password);

// AuthController отвечает за вход, смену пароля и получение профиля.
[ApiController, Route("api/auth")]
public class AuthController(Store store) : ControllerBase
{

    // POST /api/auth — проверка логина и пароля, выдача токена.
    [HttpPost]
    public IActionResult Enter(Login input)
    {
        // При поиске логина регистр букв и пробелы по краям не учитываются.
        var login=input.Username.Trim().ToLowerInvariant();
        var data=store.Records;
        // Учётная запись руководителя хранится отдельно от списка исполнителей.
        var admin=login=="admin";
        var e=admin?data.Manager:data.Employees.Find(x=>x.Username==login);
        // Для неизвестного логина и неверного пароля ответ одинаковый — 401.
        if(e?.Hash==null || !e.Matches(input.Password)) return Unauthorized();
        // В токен входят ID, роль и версия учётной записи. По ним проверяется доступ к задачам.
        var identity = new ClaimsIdentity(new[] {
            new Claim(ClaimTypes.Name,login),
            new Claim(ClaimTypes.Role,admin?"admin":"staff"),
            new Claim(ClaimTypes.NameIdentifier,admin?"0":e!.Id.ToString()),
            new Claim("version",e.Version!)
        }, BearerTokenDefaults.AuthenticationScheme);
        // SignIn передаёт данные пользователя обработчику BearerToken, который формирует ответ с токенами.
        return SignIn(new ClaimsPrincipal(identity),BearerTokenDefaults.AuthenticationScheme);
    }

    // POST /api/auth/password — смена пароля владельца токена.
    [Authorize,HttpPost("password")]
    public IActionResult ChangePassword(PasswordChange input) {
        // Проверка пароля и сохранение выполняются под одной блокировкой.
        lock(store) {
            var d=store.Copy();
            // ID берётся из токена, поэтому клиенту не нужно передавать его в теле запроса.
            var id=int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var e=id==0?d.Manager:d.Employees.Find(x=>x.Id==id);
            if(e==null || e.Version!=User.FindFirstValue("version")) return Unauthorized();
            // Неверный текущий пароль или недопустимый новый пароль дают 400 без сохранения изменений.
            if(!e.Matches(input.Current)) return BadRequest("Неверный текущий пароль.");
            if(string.IsNullOrWhiteSpace(input.Replacement) || input.Replacement.Length is <4 or >128
                || input.Current==input.Replacement) return BadRequest("Укажите другой пароль длиной от 4 до 128 символов.");
            // Обновлённая запись заменяет прежнюю в копии данных. После сохранения нужен повторный вход.
            var changed=e.WithAccess(e.Username!,input.Replacement);
            if(id==0) d.Manager=changed;
            else d.Employees[d.Employees.IndexOf(e)]=changed;
            store.Save(d);
            return NoContent();
        }
    }
    // GET /api/auth возвращает профиль владельца токена.
    [Authorize,HttpGet]
    public object Me() {
        var id=int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        return new {id,admin=User.IsInRole("admin"),
            name=id==0?"Алексей Сергеевич Миронов":store.Records.Employees.Find(e=>e.Id==id)?.Name};
    }
}

// Сотрудник и его учётная запись. Назначать задачи можно и сотруднику без логина.
public record Employee(int Id,string Name,string? Username=null,string? Hash=null,string? Version=null) {

    // Проверка введённого пароля по сохранённому хешу.
    public bool Matches(string password) => Hash!=null && new PasswordHasher<Employee>()
        .VerifyHashedPassword(this,Hash,password)!=PasswordVerificationResult.Failed;
    // При выдаче доступа или смене пароля создаются новый хеш и новая версия учётной записи.
    public Employee WithAccess(string login,string password) => this with {
        Username=login, Hash=new PasswordHasher<Employee>().HashPassword(this,password),
        Version=Guid.NewGuid().ToString()
    };
    // Нагрузка равна числу незавершённых задач этого сотрудника, включая просроченные.
    public int Load(IEnumerable<WorkItem> tasks) => tasks.Count(t=>t.EmployeeId==Id && !t.Done);
}

// Проект объединяет задачи с одинаковым ProjectId. Общий срок проекта необязателен.
public record Project(int Id,string Name,DateOnly? Deadline=null) {

    // Готовность проекта — доля завершённых задач в процентах.
    public int Progress(IEnumerable<WorkItem> tasks) {
        // В знаменатель входят все задачи проекта, в числитель только завершённые.
        var list=tasks.Where(t=>t.ProjectId==Id).ToList();
        // Для пустого проекта готовность равна 0 %. Целочисленное деление отбрасывает дробную часть.
        return list.Count==0 ? 0 : 100*list.Count(t=>t.Done)/list.Count;
    }
}

// Задача связана с исполнителем по EmployeeId и с проектом по ProjectId.
public record WorkItem(int Id,string Name,int EmployeeId,int ProjectId,DateOnly Due,string Status,string Priority="Средний",string Description="") {

    // Признаки завершения и просрочки вычисляются по статусу и сроку задачи.
    public bool Done => Status=="Готово";
    // Задача со сроком на сегодня станет просроченной только завтра, если останется незавершённой.
    public bool Late => !Done && Due<DateOnly.FromDateTime(DateTime.Today);
}

// Data объединяет учётную запись руководителя, три списка записей и общий счётчик ID.
// Начальные данные для первого запуска. Сроки задач отсчитываются от даты создания набора.
public class Data {
    static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);
    public Employee Manager {get;set;}=new(0,"Алексей Сергеевич Миронов");

    // Версия формата файла нужна для загрузки данных из предыдущих версий приложения.
    public int Schema {get;set;}
    public List<Employee> Employees {get;set;} = [new(1,"Анна Белова"),new(2,"Марк Волков"),new(3,"Ирина Орлова")];
    public List<Project> Projects {get;set;} = [new(1,"Сайт компании",Today.AddDays(6)),new(2,"Офисный переезд",Today.AddDays(10))];

    // Первые два числа после названия задачи — ID исполнителя и ID проекта.
    public List<WorkItem> Tasks {get;set;} = [
        new(1,"Согласовать макет главной",1,1,Today.AddDays(-2),"В работе","Высокий","Собрать замечания команды к макету, согласовать правки с дизайнером и отправить итоговый вариант руководителю."),
        new(2,"Подготовить тексты для сайта",2,1,Today.AddDays(3),"В плане"),
        new(3,"Проверить форму заявки",1,1,Today.AddDays(4),"В плане"),
        new(4,"Заказать пропуска",3,2,Today,"Готово"),
        new(5,"Обновить адрес в справочнике",1,2,Today.AddDays(7),"В работе","Низкий","Обновить адрес и схему проезда в карточке компании."),
        new(6,"Составить схему рассадки",2,2,Today.AddDays(1),"В работе","Высокий","Отметить рабочие места отделов и согласовать расположение переговорной.")];
    // Новые сотрудники, проекты и задачи получают номера из общего счётчика.
    public int Next {get;set;}=7;
}

// Store хранит текущее состояние в памяти и сохраняет изменения в tasks.json.
public class Store {
    // Путь к данным отсчитывается от каталога приложения, независимо от папки запуска.
    private static readonly string FileName=Path.Combine(AppContext.BaseDirectory,"tasks.json");

    // При первом запуске используются начальные данные, при последующих — содержимое файла.
    public Data Records {get;private set;}=File.Exists(FileName)
        ? JsonSerializer.Deserialize<Data>(File.ReadAllText(FileName))! : new();

    // Настройка учебных учётных записей при создании или обновлении файла данных.
    public Store() {
        // Schema отмечает версию формата данных. Повторный запуск сохраняет уже заданные пароли.
        if(Records.Schema>=2) return;
        Records.Manager=Records.Manager.WithAccess("admin","admin");
        // Schema отмечает версию формата данных. Повторный запуск сохраняет уже заданные пароли.
        if(Records.Schema==0) {
        // Прежние файлы могут содержать удалённых или переименованных сотрудников.
        // Словарь связывает исходные ID сотрудников с логинами для первого входа.
        var logins=new Dictionary<int,string>{{1,"anna"},{2,"mark"},{3,"irina"}};
        Records.Employees=Records.Employees.Select(e=>logins.TryGetValue(e.Id,out var login)
            ? e.WithAccess(login,login) : e).ToList();
        }
        Records.Schema=2;
        Save(Records);
    }
    // Copy создаёт рабочую копию для изменений, которые ещё могут не пройти проверку.
    // После сериализации и чтения копия содержит собственные списки сотрудников, проектов и задач.
    public Data Copy()=>JsonSerializer.Deserialize<Data>(JsonSerializer.Serialize(Records))!;

    // Save записывает данные на диск и только затем обновляет Records в памяти.
    public void Save(Data data) {
        // Основной файл заменяется только после полной записи временного файла.
        File.WriteAllText(FileName+".tmp",JsonSerializer.Serialize(data));
        File.Move(FileName+".tmp",FileName,true);
        Records=data;
    }
}
