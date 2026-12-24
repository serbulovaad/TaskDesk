using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

public record Entry(string Name,int EmployeeId=0,int ProjectId=0,DateOnly Due=default,string Status="В плане",string? Username=null,string? Password=null,bool? Access=null,
    DateOnly? Deadline=null,string Priority="Средний",string Description="");
public record Batch(int[] Ids,string? Status=null,int? EmployeeId=null);
public record Change(string Status);

[ApiController,Authorize,Route("api/{kind:regex(^(tasks|employees|projects)$)}")]
public class DirectoryController(Store store):ControllerBase {
    Data Data => store.Records;
    static bool Valid(string s)=>s is "В плане" or "В работе" or "Готово";
    [HttpGet]
    public IActionResult List(string kind) {
        var d=Data;
        if(kind=="employees") return Ok(d.Employees.Select(e=>new {
            e.Id,e.Name,active=e.Load(d.Tasks),access=e.Hash!=null,
            username=User.IsInRole("admin")?e.Username:null
        }));
        if(kind=="projects") return Ok(d.Projects.Select(p=>new {p.Id,p.Name,p.Deadline,progress=p.Progress(d.Tasks)}));
        return Ok(d.Tasks);
    }

    [Authorize(Roles="admin"),HttpPost]
    public IActionResult Create(string kind,Entry input)=>Write(kind,null,input);

    [Authorize(Roles="admin"),HttpPut("{id:int}")]
    public IActionResult Update(string kind,int id,Entry input)=>Write(kind,id,input);

    [Authorize(Roles="admin"),HttpDelete("{id:int}")]
    public IActionResult Delete(string kind,int id)=>Write(kind,id,null);

    // Меняем копию. При ошибке исходные записи остаются целыми.
    IActionResult Write(string kind,int? id,Entry? input) {
        lock(store) {
            var d=store.Copy();
            int key=id??d.Next++;
            var name=input?.Name.Trim()??"";
            if(input!=null && name.Length is <2 or >80) return BadRequest("Название должно содержать от 2 до 80 символов.");
            if(kind=="employees") {
                if(input==null && d.Tasks.Any(t=>t.EmployeeId==key))
                    return Conflict("Сначала переназначьте все задачи сотрудника.");
                var old=d.Employees.Find(e=>e.Id==key);
                if(id!=null && d.Employees.RemoveAll(e=>e.Id==key)==0) return NotFound();
                if(input!=null) {
                    var employee=new Employee(key,name);
                    if(input.Access ?? (input.Username!=null || old?.Hash!=null)) {
                        var login=(input.Username??old?.Username??"").Trim().ToLowerInvariant();
                        if(!System.Text.RegularExpressions.Regex.IsMatch(login,@"^[a-z0-9._-]{4,32}$"))
                            return BadRequest("Логин должен содержать 4–32 символа латиницы, цифры, точку, дефис или подчёркивание.");
                        if(login=="admin" || d.Employees.Any(e=>e.Username==login))
                            return Conflict("Этот логин уже занят.");
                        if(string.IsNullOrEmpty(input.Password) && old?.Hash!=null && login==old.Username)
                            employee=old with {Name=name};
                        else {
                            if(string.IsNullOrWhiteSpace(input.Password) || input.Password.Length is <4 or >128)
                                return BadRequest("При выдаче доступа или смене логина укажите пароль от 4 до 128 символов.");
                            employee=employee.WithAccess(login,input.Password);
                        }
                    }
                    d.Employees.Add(employee);
                }
            } else if(kind=="projects") {
                if(input==null && d.Tasks.Any(t=>t.ProjectId==key)) return Conflict("Сначала перенесите задачи проекта.");
                if(id!=null && d.Projects.RemoveAll(p=>p.Id==key)==0) return NotFound();
                if(input!=null) d.Projects.Add(new(key,name,input.Deadline));
            } else {
                if(id!=null && d.Tasks.RemoveAll(t=>t.Id==key)==0) return NotFound();
                if(input!=null) {
                    if(!d.Employees.Any(e=>e.Id==input.EmployeeId) || !d.Projects.Any(p=>p.Id==input.ProjectId)
                        || input.Due==default || !Valid(input.Status)) return BadRequest("Проверьте исполнителя, проект, срок и статус.");
                    if(input.Priority is not ("Низкий" or "Средний" or "Высокий") || input.Description.Length>3000)
                        return BadRequest("Проверьте приоритет и описание.");
                    d.Tasks.Add(new(key,name,input.EmployeeId,input.ProjectId,input.Due,input.Status,input.Priority,input.Description.Trim()));
                }
            }
            store.Save(d);
            if(input==null) return NoContent();
            return id==null ? StatusCode(201,new {id=key}) : Ok(new {id=key});
        }
    }

    [Authorize(Roles="admin"),HttpPatch("batch")]
    public IActionResult EditMany(string kind,Batch input) {
        if(kind!="tasks") return NotFound();
        lock(store) {
            var d=store.Copy();
            var ids=input.Ids.ToHashSet();
            if(ids.Count==0 || (input.EmployeeId==null && input.Status==null)
                || (input.Status!=null && !Valid(input.Status))
                || (input.EmployeeId!=null && !d.Employees.Any(e=>e.Id==input.EmployeeId)))
                return BadRequest("Проверьте выделение и параметры изменения.");
            if(d.Tasks.Count(t=>ids.Contains(t.Id))!=ids.Count) return Conflict("Список задач изменился. Обновите страницу.");
            d.Tasks=d.Tasks.Select(t=>!ids.Contains(t.Id)?t:t with {
                Status=input.Status??t.Status,EmployeeId=input.EmployeeId??t.EmployeeId
            }).ToList();
            store.Save(d);
            return NoContent();
        }
    }

    [HttpPatch("{id:int}/status")]
    public IActionResult SetStatus(string kind,int id,Change input) {
        if(kind!="tasks") return NotFound();
        lock(store) {
            var t=Data.Tasks.Find(t=>t.Id==id);
            if(t==null) return NotFound();
            if(!User.IsInRole("admin") && t.EmployeeId.ToString()!=User.FindFirstValue(ClaimTypes.NameIdentifier)) return Forbid();
            return Write(kind,id,new(t.Name,t.EmployeeId,t.ProjectId,t.Due,input.Status,Priority:t.Priority,Description:t.Description));
        }
    }
}

[ApiController,Authorize,Route("api/reports")]
public class ReportsController(Store store):ControllerBase {
    [HttpGet("load")]
    public object Load() {
        var d=store.Records;
        return d.Employees.Select(e=>new {e.Id,e.Name,value=e.Load(d.Tasks)}).OrderByDescending(x=>x.value);
    }
    [HttpGet("progress")]
    public object Progress() {
        var d=store.Records;
        return d.Projects.Select(p=>new {p.Id,p.Name,p.Deadline,value=p.Progress(d.Tasks)});
    }
    [HttpGet("late")]
    public object Late() {
        var d=store.Records;
        return from t in d.Tasks.Where(t=>t.Late)
            join e in d.Employees on t.EmployeeId equals e.Id
            join p in d.Projects on t.ProjectId equals p.Id
            orderby t.Due select new {t.Id,t.Name,t.Due,t.Priority,value=e.Name+" · "+p.Name};
    }
}
