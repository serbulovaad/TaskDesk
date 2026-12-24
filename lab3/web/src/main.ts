import {Picker} from './picker';
import {Component,inject,signal} from '@angular/core';
import {bootstrapApplication} from '@angular/platform-browser';
import {Router,RouterLink,RouterOutlet,provideRouter,withRouterConfig,NavigationEnd} from '@angular/router';
import {FormsModule} from '@angular/forms';

// Маршруты используют общий шаблон Desk. Текущий раздел определяется по адресу страницы.
@Component({template:''})
class Page {}

// Корневой компонент хранит данные разделов, состояние форм и фильтры.
@Component({selector:'app-root',imports:[Picker,RouterLink,RouterOutlet,FormsModule],templateUrl:'./app.html'})
class Desk {
  router=inject(Router);
  refresh=signal(0);
  titles:any={tasks:'Задачи',projects:'Проекты',employees:'Сотрудники',reports:'Отчёты'};
  routes=Object.keys(this.titles);
  statuses=['В плане','В работе','Готово'];
  priorities=['Высокий','Средний','Низкий'];priority='';activeOnly=false;
  detail:any; pass:any; passError=''; selected=new Set<number>(); bulk=false; batchStatus=''; batchEmployee=0;
  page='tasks'; user:any; login=''; password=''; message=''; cards=true;
  data:any={tasks:[],employees:[],projects:[]}; reports:any[]=[];
  draft:any; query=''; filter=''; employee=0; project=0; late=false; sort='due'; direction=1;

  // При переходе между разделами сбрасываются черновик и прежние фильтры.
  constructor(){
    // После перехода из отчёта параметры адреса задают фильтры списка задач.
    this.router.events.subscribe(event=>{
      if(event instanceof NavigationEnd){
        this.page=event.urlAfterRedirects.slice(1).split(/[?#]/)[0];
        this.draft=null; this.message=''; this.reset();
        const params=this.router.parseUrl(event.urlAfterRedirects).queryParams;
        if(this.page==='tasks'){
          this.employee=Number(params['employee'])||0;
          this.project=Number(params['project'])||0;
          this.late=!!params['late'];this.filter=params['status']||'';
          this.activeOnly=!!params['active'];this.priority=params['priority']||'';
        }
        this.direction=1; this.sort=this.page==='tasks'?'due':'name';
        this.refresh.update(x=>x+1);
      }
    });
    // При перезагрузке вкладки сохранённый токен позволяет заново запросить профиль.
    if(sessionStorage.getItem('token')) this.run(()=>this.load());
  }
  // Общий метод отправки HTTP-запросов к Web API и обработки ответов.
  // При входе отправляются логин и пароль. Остальные запросы используют токен текущей вкладки.
  async request(path:string,method='GET',body?:unknown){
    const res=await fetch('/api/'+path,{method,headers:{'Content-Type':'application/json',
      ...(path==='auth'&&method==='POST'?{}:{Authorization:'Bearer '+(sessionStorage.getItem('token')||'')})},body:JSON.stringify(body)});
    // Ответ 401 сбрасывает сеанс. При 403 пользователь остаётся в системе.
    if(res.status===401){ this.logout(); throw Error(method==='POST'&&path==='auth'?'Проверьте логин и пароль':'Войдите заново'); }
    if(!res.ok){
      const error=await res.text();
      throw Error(res.status===403?'Недостаточно прав':error.startsWith('{')?'Проверьте поля формы':error||'Запись не найдена');
    }
    // После DELETE и массового PATCH сервер возвращает 204 без тела для разбора.
    return res.status===204?null:res.json();
  }
  // Общий обработчик выводит сообщение об ошибке и обновляет представление после операции.
  async run(action:()=>Promise<void>){
    this.message='';
    try { await action(); } catch(e:any){this.message=e.message;}
    this.refresh.update(x=>x+1);
  }
  // Вход по логину и паролю с последующей загрузкой данных.
  enter(){this.run(async()=>{
    const result=await this.request('auth','POST',{username:this.login,password:this.password});
    // В пределах вкладки токен сохраняется при перезагрузке страницы.
    sessionStorage.setItem('token',result.accessToken);
    this.password=''; await this.load();
  });}
  // Выход очищает токен, закрывает диалоги и сбрасывает фильтры.
  logout(){sessionStorage.removeItem('token'); this.user=this.draft=this.detail=this.pass=null;document.querySelectorAll('dialog[open]').forEach(x=>(x as HTMLDialogElement).close());this.password='';this.reset();this.router.navigateByUrl('/tasks');}
  // Загрузка профиля, трёх списков и сводных отчётов с сервера.
  // После записи данные и отчёты запрашиваются заново, чтобы показатели учитывали изменения.
  async load(){
    this.user=await this.request('auth');
    for(const key of ['employees','projects','tasks']) this.data[key]=await this.request(key);
    this.reports=[];
    for(const [key,title] of [['load','Активные задачи по сотрудникам'],['progress','Готовность проектов, %'],['late','Просроченные задачи']])
      this.reports.push({title,items:await this.request('reports/'+key)});
  }
  // Подстановка имени сотрудника или названия проекта по ID.
  name(key:string,id:number){return this.data[key].find((x:any)=>x.id===id)?.name;}
  reset(){
    this.cancelBulk();this.activeOnly=false;this.query=this.filter=this.priority='';this.employee=this.project=0;this.late=false;
  }
  // Сброс фильтров также убирает параметры перехода из отчёта.
  clearFilters(){
    this.reset();
    if(this.router.url.includes('?')) this.router.navigateByUrl('/tasks',{replaceUrl:true});
  }
  get employees(){
    return [...this.data.employees].sort((a,b)=>a.name.localeCompare(b.name,'ru'));
  }
  // Подготовка строк текущего раздела для таблицы и карточек.
  // Сначала к задачам добавляются имена исполнителей и проектов, затем применяются поиск и сортировка.
  get rows(){
    return (this.data[this.page]||[]).map((t:any)=>({...t,employee:this.name('employees',t.employeeId),project:this.name('projects',t.projectId)}))
      .filter((t:any)=>[t.name,t.employee,t.project,t.description].join(' ').toLowerCase().includes(this.query.trim().toLowerCase())
        && (!this.priority||t.priority===this.priority) && (!this.activeOnly||!t.done) && (!this.filter||t.status===this.filter)&& (!this.employee||t.employeeId===this.employee)
        && (!this.project||t.projectId===this.project) && (!this.late||t.late))
      // Порядок приоритетов задан списком priorities. Пустые сроки остаются в конце.
      .sort((a:any,b:any)=>{
        const x=a[this.sort], y=b[this.sort];
        if(x==null||y==null)return Number(x==null)-Number(y==null);
        if(this.sort==='priority')return this.direction*(this.priorities.indexOf(x)-this.priorities.indexOf(y));
        return this.direction*String(x).localeCompare(String(y),'ru',{numeric:true});
      });
  }
  date(value:string){return value?value.split('-').reverse().join('.'):'Без срока';}
  // Счётчики учитывают весь список задач независимо от текущих фильтров.
  get summary(){
    const tasks=this.data.tasks;
    return [
      {label:'Всего задач',count:tasks.length,params:{}},
      {label:'В работе',count:tasks.filter((t:any)=>t.status==='В работе').length,params:{status:'В работе'}},
      {label:'Завершено',count:tasks.filter((t:any)=>t.done).length,params:{status:'Готово'}},
      {label:'Просрочено',count:tasks.filter((t:any)=>t.late).length,params:{late:1}}
    ];
  }
  // Карточка задачи открывается по ID выбранной строки.
  show(t:any,dialog:HTMLDialogElement){this.detail=this.data.tasks.find((x:any)=>x.id===t.id);dialog.showModal();}

  // После смены пароля для следующего входа потребуется новый токен.
  async passwordSubmit(dialog:HTMLDialogElement){
    try{
      await this.request('auth/password','POST',{current:this.pass.current,replacement:this.pass.replacement});
      dialog.close();this.logout();alert('Пароль изменён. Войдите с новым паролем.');
    }catch(e:any){this.passError=e.message;}
    this.refresh.update(x=>x+1);
  }
  // Выбор задач для группового изменения по их ID.
  cancelBulk(){this.selected.clear();this.bulk=false;this.batchStatus='';this.batchEmployee=0;}
  toggle(id:number){this.selected.has(id)?this.selected.delete(id):this.selected.add(id);}
  // В массовую операцию попадают только отмеченные задачи, видимые после фильтрации.
  get picked(){return this.rows.filter((t:any)=>this.selected.has(t.id)).map((t:any)=>t.id);}
  toggleAll(){this.selected=new Set(this.picked.length===this.rows.length?[]:this.rows.map((t:any)=>t.id));}
  // Один PATCH передаёт выбранные ID и новые значения статуса или исполнителя.
  applyBatch(){
    const ids=this.picked;
    if(!ids.length||!confirm('Применить изменения к выбранным задачам ('+ids.length+')?'))return;
    this.run(async()=>{
      await this.request('tasks/batch','PATCH',{ids,status:this.batchStatus||null,employeeId:this.batchEmployee||null});
      this.cancelBulk();await this.load();
    });
  }
  // Повторный выбор того же столбца меняет направление сортировки.
  order(key:string){this.direction=this.sort===key?-this.direction:1;this.sort=key;}
  // Форма редактирует копию строки. При отмене исходная запись остаётся без изменений.
  edit(t?:any){this.cancelBulk();window.scrollTo(0,0);this.message=''; this.draft=t?{...t,original:t.username}:{name:'',priority:'Средний',description:'',employeeId:this.employee||this.data.employees[0]?.id,projectId:this.project||this.data.projects[0]?.id,status:this.statuses[0]};}
  // Сохранение новой или отредактированной записи из формы.
  save(){this.run(async()=>{
    const t=this.draft;if(this.page==='projects'&&!t.deadline)t.deadline=null;
    // Наличие ID у черновика определяет метод запроса и адрес записи.
    await this.request(this.page+(t.id?'/'+t.id:''),t.id?'PUT':'POST',t);
    this.draft=null; await this.load();
  });}
  // После подтверждения удаления список заново загружается с сервера.
  remove(t:any){if(confirm('Удалить «'+t.name+'»?')) this.run(async()=>{await this.request(this.page+'/'+t.id,'DELETE');await this.load();});}
  // Быстрая смена статуса одной задачи без отправки всей формы.
  change(t:any,status:string){this.run(async()=>{await this.request('tasks/'+t.id+'/status','PATCH',{status});await this.load();});}
}

// Запуск Angular и регистрация маршрутов четырёх разделов.
bootstrapApplication(Desk,{providers:[provideRouter([...['tasks','employees','projects','reports'].map(path=>({path,component:Page})),{path:'**',redirectTo:'tasks'}],withRouterConfig({onSameUrlNavigation:'reload'}))]});
