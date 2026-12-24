import {Component,Input,Output,EventEmitter,HostListener,ElementRef,inject} from '@angular/core';
import {FormsModule} from '@angular/forms';

// Выпадающий список для поиска сотрудника или проекта по имени.
@Component({
 selector:'picker',imports:[FormsModule],
 template:`
 <button class="pick" [attr.aria-expanded]="opened" [attr.aria-label]="label" (click)="toggle(search)">{{selected}}</button>
 <div class="options" [hidden]="!opened" (keydown.escape)="close()">
   <input #search type="search" [placeholder]="label" [(ngModel)]="term" (keydown.enter)="first()">
   @if(!term){
    @if(me){<button class="self" (click)="choose(me.id)">{{me.name}} · Только мои</button>}
    <button (click)="choose(0)">{{label}}</button>
   }
   @for(item of found;track item.id){<button [class.active]="item.id===value" (click)="choose(item.id)">{{item.name}}</button>}
   @empty{<aside>Ничего не найдено</aside>}
 </div>`
})
export class Picker {
 @Input() items:any[]=[];
 @Input() label='';
 @Input() me:any;
 // Нулевое значение снимает фильтр по исполнителю или проекту.
 @Input() value=0;
 // Родительский компонент получает ID выбранной записи через событие valueChange.
 @Output() valueChange=new EventEmitter<number>();
 host=inject(ElementRef);
 opened=false;term='';
 get selected(){return this.items.find(i=>i.id===this.value)?.name||this.label;}

 // Поиск по части названия без учёта регистра.
 get found(){return this.items.filter(i=>i.name.toLowerCase().includes(this.term.trim().toLowerCase()));}
 toggle(field:HTMLInputElement){this.opened=!this.opened;this.term='';if(this.opened)setTimeout(()=>field.focus());}
 close(){this.opened=false;this.term='';}
 // Enter выбирает первый результат поиска.
 first(){if(this.found.length)this.choose(this.found[0].id);}
 // Выбранный ID передаётся родительской форме, затем список закрывается.
 choose(id:number){this.valueChange.emit(id);this.close();}
 // Щелчок вне компонента закрывает список без изменения выбора.
 @HostListener('document:click',['$event.target'])
 outside(el:Node){if(!this.host.nativeElement.contains(el))this.close();}
}
