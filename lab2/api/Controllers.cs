using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

// Данные из тела запросов на создание, редактирование и смену статуса
// Entry содержит поля для создания и редактирования. Набор обязательных полей зависит от вида записи.
public record Entry(string Name,int EmployeeId=0,int ProjectId=0,DateOnly Due=default,string Status="В плане",string? Username=null,string? Password=null,bool? Access=null,
    DateOnly? Deadline=null,string Priority="Средний",string Description="");
// Для группы задач можно изменить статус, исполнителя или оба поля сразу.
public record Batch(int[] Ids,string? Status=null,int? EmployeeId=null);

// Для смены статуса одной задачи ID передаётся в адресе, а новый статус — в теле запроса.
public record Change(string Status);

// DirectoryController обрабатывает запросы к сотрудникам, проектам и задачам.
// Значение kind берётся из URL. Например, для GET /api/employees это employees.
[ApiController,Authorize,Route("api/{kind:regex(^(tasks|employees|projects)$)}")]
public class DirectoryController(Store store):ControllerBase {
    // Текущее состояние хранилища и допустимые значения статуса задачи.
    Data Data => store.Records;
    static bool Valid(string s)=>s is "В плане" or "В работе" or "Готово";

    // GET /api/{kind} — список записей выбранного раздела для вошедшего пользователя.
    [HttpGet]
    public IActionResult List(string kind) {
        var d=Data;
        // Select формирует ответ без хешей паролей. Логин виден только администратору.
        if(kind=="employees") return Ok(d.Employees.Select(e=>new {
            e.Id,e.Name,active=e.Load(d.Tasks),access=e.Hash!=null,
            username=User.IsInRole("admin")?e.Username:null
        }));
        // Для каждого проекта Progress вычисляет готовность по связанным с ним задачам.
        if(kind=="projects") return Ok(d.Projects.Select(p=>new {p.Id,p.Name,p.Deadline,progress=p.Progress(d.Tasks)}));
        // Оставшийся допустимый маршрут — GET /api/tasks. В ответ попадает весь список задач.
        return Ok(d.Tasks);
    }

    // POST /api/{kind} — создание записи по данным из тела запроса.
    [Authorize(Roles="admin"),HttpPost]
    public IActionResult Create(string kind,Entry input)=>Write(kind,null,input);

    // PUT /api/{kind}/{id} — замена существующей записи с сохранением её ID.
    [Authorize(Roles="admin"),HttpPut("{id:int}")]
    public IActionResult Update(string kind,int id,Entry input)=>Write(kind,id,input);

    // DELETE /api/{kind}/{id} — удаление записи по ID.
    [Authorize(Roles="admin"),HttpDelete("{id:int}")]
    public IActionResult Delete(string kind,int id)=>Write(kind,id,null);

    // Write обрабатывает три операции. Без id создаётся запись, без input удаляется, при наличии обоих обновляется.
    // Изменения сначала вносятся в копию. При ошибке проверки исходные записи остаются целыми.
    IActionResult Write(string kind,int? id,Entry? input) {
        // Пока сохраняется копия, другой запрос на запись ждёт освобождения блокировки.
        lock(store) {
            var d=store.Copy();
            // При создании Next выдаёт новый ID. При изменении и удалении используется ID из URL.
            int key=id??d.Next++;
            // Общее ограничение для имён сотрудников и названий задач и проектов — от 2 до 80 символов после обрезки пробелов.
            var name=input?.Name.Trim()??"";
            if(input!=null && name.Length is <2 or >80) return BadRequest("Название должно содержать от 2 до 80 символов.");

            // Сотрудники. При удалении проверяются назначенные задачи, при записи — параметры доступа.
            if(kind=="employees") {
                // Удаление исполнителя оставило бы задачи со ссылкой на отсутствующего сотрудника.
                if(input==null && d.Tasks.Any(t=>t.EmployeeId==key))
                    return Conflict("Сначала переназначьте все задачи сотрудника.");
                // Для PUT и DELETE старая запись удаляется из копии. При PUT её заменит новая запись с тем же ID.
                var old=d.Employees.Find(e=>e.Id==key);
                if(id!=null && d.Employees.RemoveAll(e=>e.Id==key)==0) return NotFound();
                if(input!=null) {
                    var employee=new Employee(key,name);
                    // При Access=false остаётся только карточка сотрудника. Без Access учитываются логин и прежний доступ.
                    if(input.Access ?? (input.Username!=null || old?.Hash!=null)) {
                        var login=(input.Username??old?.Username??"").Trim().ToLowerInvariant();
                        // Логин должен соответствовать формату, быть свободным и отличаться от зарезервированного admin.
                        if(!System.Text.RegularExpressions.Regex.IsMatch(login,@"^[a-z0-9._-]{4,32}$"))
                            return BadRequest("Логин должен содержать 4–32 символа латиницы, цифры, точку, дефис или подчёркивание.");
                        if(login=="admin" || d.Employees.Any(e=>e.Username==login))
                            return Conflict("Этот логин уже занят.");
                        // При переименовании сотрудника с тем же логином сохраняются пароль и действующие токены.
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
                // Проекты. Пока на проект ссылается хотя бы одна задача, удалить его нельзя (409).
                if(input==null && d.Tasks.Any(t=>t.ProjectId==key)) return Conflict("Сначала перенесите задачи проекта.");
                if(id!=null && d.Projects.RemoveAll(p=>p.Id==key)==0) return NotFound();
                if(input!=null) d.Projects.Add(new(key,name,input.Deadline));
            } else {
                // Задачи. Для PUT и DELETE отсутствие указанного ID означает, что запись не найдена (404).
                if(id!=null && d.Tasks.RemoveAll(t=>t.Id==key)==0) return NotFound();
                if(input!=null) {
                    // Обе ссылки задачи должны вести к существующим записям.
                    if(!d.Employees.Any(e=>e.Id==input.EmployeeId) || !d.Projects.Any(p=>p.Id==input.ProjectId)
                        || input.Due==default || !Valid(input.Status)) return BadRequest("Проверьте исполнителя, проект, срок и статус.");
                    // Допустимы три уровня приоритета и описание длиной до 3000 символов.
                    if(input.Priority is not ("Низкий" or "Средний" or "Высокий") || input.Description.Length>3000)
                        return BadRequest("Проверьте приоритет и описание.");
                    d.Tasks.Add(new(key,name,input.EmployeeId,input.ProjectId,input.Due,input.Status,input.Priority,input.Description.Trim()));
                }
            }

            // Сохранение после всех проверок. DELETE возвращает 204, POST — 201, PUT — 200.
            store.Save(d);
            if(input==null) return NoContent();
            // Postman берёт id из этого ответа и подставляет его в адреса PUT и DELETE.
            return id==null ? StatusCode(201,new {id=key}) : Ok(new {id=key});
        }
    }

    // PATCH /api/tasks/batch — руководитель меняет статус или исполнителя сразу у нескольких задач.
    [Authorize(Roles="admin"),HttpPatch("batch")]
    public IActionResult EditMany(string kind,Batch input) {
        if(kind!="tasks") return NotFound();
        lock(store) {
            var d=store.Copy();
            // Повторяющиеся ID считаются один раз. Если хотя бы одна задача исчезла, вся операция отменяется.
            var ids=input.Ids.ToHashSet();
            // Для изменения нужны хотя бы одна задача и хотя бы одно новое значение.
            if(ids.Count==0 || (input.EmployeeId==null && input.Status==null)
                || (input.Status!=null && !Valid(input.Status))
                || (input.EmployeeId!=null && !d.Employees.Any(e=>e.Id==input.EmployeeId)))
                return BadRequest("Проверьте выделение и параметры изменения.");
            // Если найдены не все запрошенные ID, сервер возвращает 409 до изменения списка.
            if(d.Tasks.Count(t=>ids.Contains(t.Id))!=ids.Count) return Conflict("Список задач изменился. Обновите страницу.");
            // Для выбранных задач with создаёт копии. Поля со значением null в запросе сохраняют старые значения.
            d.Tasks=d.Tasks.Select(t=>!ids.Contains(t.Id)?t:t with {
                Status=input.Status??t.Status,EmployeeId=input.EmployeeId??t.EmployeeId
            }).ToList();
            // Все выбранные задачи сохраняются за один вызов Save. Ответ 204 не содержит тела.
            store.Save(d);
            return NoContent();
        }
    }

    // PATCH /api/tasks/{id}/status — смена статуса одной задачи.
    [HttpPatch("{id:int}/status")]
    public IActionResult SetStatus(string kind,int id,Change input) {
        if(kind!="tasks") return NotFound();
        lock(store) {
            var t=Data.Tasks.Find(t=>t.Id==id);
            if(t==null) return NotFound();
            // Сотрудник может менять статус только своей задачи. Для руководителя это ограничение снято.
            if(!User.IsInRole("admin") && t.EmployeeId.ToString()!=User.FindFirstValue(ClaimTypes.NameIdentifier)) return Forbid();
            // В Write передаётся новый статус вместе с прежними значениями остальных полей.
            return Write(kind,id,new(t.Name,t.EmployeeId,t.ProjectId,t.Due,input.Status,Priority:t.Priority,Description:t.Description));
        }
    }
}

// ReportsController формирует три сводных отчёта для вошедших пользователей.
[ApiController,Authorize,Route("api/reports")]
public class ReportsController(Store store):ControllerBase {
    // GET /api/reports/load — нагрузка сотрудников по убыванию.
    // В поле value попадает число открытых задач. Первым идёт самый загруженный сотрудник.
    [HttpGet("load")]
    public object Load() {
        var d=store.Records;
        // Select создаёт строку отчёта для каждого сотрудника, включая сотрудников без задач.
        return d.Employees.Select(e=>new {e.Id,e.Name,value=e.Load(d.Tasks)}).OrderByDescending(x=>x.value);
    }
    // GET /api/reports/progress — процент готовности каждого проекта.
    // Здесь value содержит целый процент готовности, рассчитанный методом Project.Progress.
    [HttpGet("progress")]
    public object Progress() {
        var d=store.Records;
        return d.Projects.Select(p=>new {p.Id,p.Name,p.Deadline,value=p.Progress(d.Tasks)});
    }

    // GET /api/reports/late — незавершённые задачи с истёкшим сроком.
    [HttpGet("late")]
    public object Late() {
        var d=store.Records;
        // Where отбирает просроченные задачи. Два join находят имя исполнителя и название проекта по ID.
        return from t in d.Tasks.Where(t=>t.Late)
            join e in d.Employees on t.EmployeeId equals e.Id
            join p in d.Projects on t.ProjectId equals p.Id
            // Сначала идут самые ранние сроки. В value объединены имя исполнителя и название проекта.
            orderby t.Due select new {t.Id,t.Name,t.Due,t.Priority,value=e.Name+" · "+p.Name};
    }
}
